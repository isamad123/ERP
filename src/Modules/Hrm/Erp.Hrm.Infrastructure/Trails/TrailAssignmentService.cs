using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Application.Trails;
using Erp.Hrm.Contracts.Trails;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Attendance.Location.Journeys;
using Erp.Hrm.Infrastructure.Attendance.Sites;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Hrm.Infrastructure.Relations;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Metadata;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Trails;

/// <summary>
/// A checked assignment, ready to write or to hold for a second person (its JSON is the held payload: ids, dates, the rule and the reason; no name). <paramref name="BasedOn"/> is the version
/// it replaces, with the row version the maker saw. <paramref name="Maker"/> is set when the system asks for a second person because the assignment has grown (X1, R-3335): whoever made it.
/// </summary>
internal sealed record TrailAssignmentPlan(
    Guid SeriesId, Guid CompanyId, Guid? BasedOn, long? BasedOnRowVersion, string TargetKind, IReadOnlyList<Guid> EmploymentIds, JsonElement? Rule, Guid? OrgUnitId, bool IncludeSubUnits,
    DateOnly ValidFrom, DateOnly ValidTo, string Reason, Guid? Maker = null);

/// <summary>Checks and writes versions of trail assignments on the context it is given: the caller's own, or the approval's transaction (R-1930 to R-1933).</summary>
internal sealed class TrailAssignmentWriter(HrmDbContext db, IOrgStructure org)
{
    private readonly TrailCoverage _coverage = new(db, org);

    /// <summary>The people a plan names on its first day and whether any is protected; the refusal when it names nobody or names <paramref name="maker"/> (R-1932).</summary>
    public async Task<(IReadOnlyList<(Guid Id, Guid? User)> People, bool AnyProtected, PeopleResult? Refusal)> CountAsync(TrailAssignmentPlan plan, Guid maker, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        using var rule = plan.Rule is { } json ? JsonDocument.Parse(json.GetRawText()) : null;
        var version = new TrailVersion(Guid.Empty, TrailCoverage.RuleOf(plan.TargetKind, rule, plan.OrgUnitId, plan.IncludeSubUnits), plan.EmploymentIds.ToHashSet(), plan.ValidFrom, plan.ValidTo, null, maker, null);
        var people = await _coverage.NamedAsync(plan.CompanyId, version, plan.ValidFrom, ct).ConfigureAwait(false);
        var guarded = await TrailRows.ProtectedAsync(db, (await TrailRows.PolicyAsync(db, plan.CompanyId, ct).ConfigureAwait(false))?.Id, ct).ConfigureAwait(false);
        var refusal = people.Count == 0 ? PeopleResult.Invalid(TrailErrors.Nobody) : people.Exists(p => p.User == maker) ? PeopleResult.Forbidden(TrailErrors.Own) : null;
        return (people, people.Exists(p => guarded.Contains(p.Id)), refusal);
    }

    /// <summary>Everybody <paramref name="maker"/> would have assigned with this plan (X1, R-3334): the people it names and those of the other assignments the same person made.</summary>
    public async Task<int> InAllAsync(TrailAssignmentPlan plan, IEnumerable<(Guid Id, Guid? User)> named, Guid maker, DateOnly today, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var all = await _coverage.AssignedByAsync(plan.CompanyId, maker, today, plan.SeriesId, ct).ConfigureAwait(false);
        all.UnionWith(named.Select(p => p.Id));
        return all.Count;
    }

    /// <summary>Who waits for a second person in a stored version today (X1, R-3335).</summary>
    public async Task<int> WaitingAsync(TrailAssignment row, DateOnly today, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.ApprovedBy is not null || row.TargetKind == TrailTargets.Employees || (await _coverage.ReadAsync([row], ct).ConfigureAwait(false)).FirstOrDefault() is not { } version)
        {
            return 0;
        }

        var day = row.ValidFrom > today ? row.ValidFrom : today;
        return (await _coverage.WaitingAsync(row.CompanyId, version, await _coverage.NamedAsync(row.CompanyId, version, day, ct).ConfigureAwait(false), today, ct).ConfigureAwait(false)).Count;
    }

    /// <summary>One assignment of a company is counted and written at a time, so two sent together are not both counted without the other (X1, R-3334).</summary>
    public Task<int> OneAtATimeAsync(Guid company, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"hrm.trail_assignments:" + company.ToString("D")}, 0))", ct);

    /// <summary>The target's own problems: an employee, unit or id in the rule that is not the company's.</summary>
    public async Task<Dictionary<string, string[]>> TargetAsync(TrailAssignmentPlan plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (plan.TargetKind == TrailTargets.Employees && (await CurrentAsync(plan.CompanyId, plan.EmploymentIds, ct).ConfigureAwait(false)).Count != plan.EmploymentIds.Count)
        {
            errors["employmentIds"] = [TrailErrors.EmployeeUnknown];
        }

        if (plan.OrgUnitId is { } unit && !(await org.FindAsync(OrgRecordKind.OrgUnit, [unit], ct).ConfigureAwait(false)).Any(r => r.CompanyId == plan.CompanyId))
        {
            errors["orgUnitId"] = [TrailErrors.UnitUnknown];
        }

        if (plan.Rule is { } json && PolicyRules.Parse(json, PolicyRules.Attributes).Rule is { } rule && await SiteApplicabilityService.UnknownIdsAsync(db, org, rule, plan.CompanyId, ct).ConfigureAwait(false) is { } unknown)
        {
            errors["rule"] = [unknown];
        }

        return errors;
    }

    /// <summary>The ones of the given people who work for the company now.</summary>
    public async Task<List<Guid>> CurrentAsync(Guid companyId, IReadOnlyCollection<Guid> people, CancellationToken ct)
    {
        var ids = people.ToList();
        return await db.Set<Employment>().Where(e => ids.Contains(e.Id) && e.CompanyId == companyId && TrailRows.Current.Contains(e.Status)).Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The whole series a version belongs to, locked; the refusal when the version is not the newest one, was changed meanwhile or is over.</summary>
    public async Task<(List<TrailAssignment> Series, PeopleResult? Refusal)> LockAsync(Guid id, long? rowVersion, DateOnly today, CancellationToken ct)
    {
        var seriesId = await db.Set<TrailAssignment>().AsNoTracking().Where(a => a.Id == id).Select(a => a.SeriesId).FirstAsync(ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.trail_assignments where series_id = {seriesId} order by version_no for update", ct).ConfigureAwait(false);
        var series = await db.Set<TrailAssignment>().Where(a => a.SeriesId == seriesId).OrderBy(a => a.VersionNo).ToListAsync(ct).ConfigureAwait(false);
        var newest = series.FindLast(a => a.WithdrawnAt is null);
        if (newest is null || newest.EndedAt is not null || newest.ValidTo <= today)
        {
            return (series, PeopleResult.Conflict(TrailErrors.Ended));
        }

        return (series, newest.Id != id || newest.RowVersion != rowVersion ? PeopleResult.Conflict(SiteErrors.Concurrency) : null);
    }

    /// <summary>
    /// Whether any running or planned version of a series names the user (on its first day when it has not started). A change and an end reach all of them, so such a person neither changes,
    /// ends nor approves the assignment, whichever version is named (R-1932; review S1.81b M1, R-2151).
    /// </summary>
    public async Task<bool> NamesUserAsync(IEnumerable<TrailAssignment> series, Guid user, DateOnly today, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(series);
        foreach (var row in series.Where(a => a.WithdrawnAt is null && a.EndedAt is null && a.ValidTo > today))
        {
            if (await NamesUserAsync(row, user, today, ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> NamesUserAsync(TrailAssignment row, Guid user, DateOnly today, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        var members = row.TargetKind == TrailTargets.Employees ? await db.Set<TrailAssignmentMember>().AsNoTracking().Where(m => m.AssignmentId == row.Id).Select(m => m.EmploymentId).ToListAsync(ct).ConfigureAwait(false) : [];
        var named = await _coverage.NamedAsync(row.CompanyId, TrailCoverage.VersionOf(row, members), row.ValidFrom > today ? row.ValidFrom : today, ct).ConfigureAwait(false);
        return await OwnEmployment.AnyAsync(db, [.. named.Select(p => p.Id)], user, ct).ConfigureAwait(false);
    }

    /// <summary>Lets the next version take over on <paramref name="day"/>: what runs ends then, what has not started by then is withdrawn.</summary>
    public async Task MakeRoomAsync(IEnumerable<TrailAssignment> series, DateOnly day, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(series);
        foreach (var row in series)
        {
            switch (TrailRules.EffectOn(row.ValidFrom, row.ValidTo!.Value, row.WithdrawnAt is not null || row.EndedAt is not null, day))
            {
                case TrailEffect.End:
                    row.ValidTo = day;
                    break;
                case TrailEffect.Withdraw:
                    (row.WithdrawnAt, row.WithdrawnBy) = (now, actor);
                    break;
                default:
                    continue;
            }

            EmploymentApplier.Bump(row, now, actor);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false); // before the next version is added: the database refuses two versions of a series on one day
    }

    /// <summary>Ends the series now (R-1931): what runs stops at this instant, what has not started is withdrawn; then every running session nobody else's assignment covers is closed.</summary>
    public async Task EndNowAsync(IReadOnlyCollection<TrailAssignment> series, DateOnly today, TimeZoneInfo zone, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(series);
        foreach (var row in series.Where(r => r.WithdrawnAt is null && r.EndedAt is null && r.ValidTo > today))
        {
            if (row.ValidFrom > today)
            {
                (row.WithdrawnAt, row.WithdrawnBy) = (now, actor);
            }
            else
            {
                (row.EndedAt, row.EndedBy) = (now, actor);
                row.ValidTo = today.AddDays(1);
            }

            EmploymentApplier.Bump(row, now, actor);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await _coverage.CloseAsync(series.First().CompanyId, zone, now, now, actor, ct).ConfigureAwait(false);
    }

    /// <summary>After an assignment was written: its maker may now have assigned more people than one person may, so running sessions of newcomers of their other assignments end (R-3336).</summary>
    public Task<int> CloseUncoveredAsync(Guid company, TimeZoneInfo zone, DateTimeOffset now, Guid actor, CancellationToken ct) => _coverage.CloseAsync(company, zone, now, now, actor, ct);

    /// <summary>Writes the plan as the next version of its series (the first of a new one); the caller holds the transaction and has made every check.</summary>
    public async Task<TrailAssignment> AddAsync(TrailAssignmentPlan plan, IReadOnlyCollection<TrailAssignment> series, IReadOnlyCollection<(Guid Id, Guid? User)> people, Guid maker, Guid? approver, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(series);
        var row = new TrailAssignment
        {
            Id = series.Count == 0 ? plan.SeriesId : Guid.CreateVersion7(now),
            CompanyId = plan.CompanyId,
            SeriesId = plan.SeriesId,
            VersionNo = series.Count == 0 ? 1 : series.Max(a => a.VersionNo) + 1,
            TargetKind = plan.TargetKind,
            Rule = plan.Rule is { } json ? JsonDocument.Parse(json.GetRawText()) : null,
            OrgUnitId = plan.OrgUnitId,
            IncludeSubUnits = plan.IncludeSubUnits,
            PeopleCount = people.Count,
            Reason = plan.Reason,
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
        var kept = plan.TargetKind == TrailTargets.Employees ? plan.EmploymentIds : approver is null ? [.. people.Select(p => p.Id)] : [];
        db.AddRange(kept.Select(e => new TrailAssignmentMember { Id = Guid.CreateVersion7(now), CompanyId = plan.CompanyId, AssignmentId = row.Id, EmploymentId = e, CreatedAt = now, CreatedBy = maker }));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return row;
    }

    /// <summary>The database refusals of the two tables, as keys.</summary>
    public static PeopleResult? Refusal(PostgresException pg) => pg.ConstraintName switch
    {
        "ex_trail_assignments_series_id" or "uq_trail_assignments_series_id_version_no" or "ck_trail_assignments_rules" => PeopleResult.Conflict(SiteErrors.Concurrency),
        "fk_trail_assignment_members_employment_id" => PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentIds"] = [TrailErrors.EmployeeUnknown] }),
        _ => null,
    };
}

/// <summary>
/// Who may be recorded (slice S1.81b, CR-199 Part B; R-1930 to R-1933, FR-XM-32). The server counts the people on the first day; more than the company's number, any number while there is none, or
/// anybody protected waits for a second person (kind <c>hrm.trail.assign</c>). Counted are all people the same person has assigned and whose assignment still runs or is planned, not those of one
/// assignment alone (X1, R-3334). Ending never waits and works at once.
/// </summary>
internal sealed class TrailAssignmentService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IOrgStructure org,
    IHeldChanges held,
    EmploymentApplier applier,
    CaseCalendar calendar) : ITrailAssignmentService
{
    /// <summary>The most assignments one list answers, newest first.</summary>
    private const int Listed = 200;

    private readonly TrailAssignmentWriter _writer = new(db, org);
    private readonly TrailPeople _people = new(db, scope, fields, accessLog, org);

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(Guid? companyId, bool includeEnded, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (await RefusedAsync(companyId, ct).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var company = companyId!.Value;
        var today = await applier.TodayAsync(company, clock.UtcNow, ct).ConfigureAwait(false);
        var query = db.Set<TrailAssignment>().AsNoTracking().Where(a => a.CompanyId == company);
        if (!includeEnded)
        {
            query = query.Where(a => a.WithdrawnAt == null && a.EndedAt == null && a.ValidTo > today);
        }

        var rows = await query.OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id).Take(Listed).ToListAsync(ct).ConfigureAwait(false);
        var series = rows.Select(r => r.SeriesId).Distinct().ToList();
        var newest = await db.Set<TrailAssignment>().AsNoTracking().Where(a => series.Contains(a.SeriesId) && a.WithdrawnAt == null)
            .GroupBy(a => a.SeriesId).Select(g => new { g.Key, Version = g.Max(a => a.VersionNo) }).ToDictionaryAsync(g => g.Key, g => g.Version, ct).ConfigureAwait(false);
        var ids = rows.Where(r => r.TargetKind == TrailTargets.Employees).Select(r => r.Id).ToList(); // who a rule or a unit named when it was made is not a list of names (R-3335)
        var members = (await db.Set<TrailAssignmentMember>().AsNoTracking().Where(m => ids.Contains(m.AssignmentId)).Select(m => new { m.AssignmentId, m.EmploymentId }).ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(m => m.AssignmentId, m => m.EmploymentId);
        var (people, _) = await _people.ListAsync(await _people.ReadableAsync([.. members.SelectMany(m => m).Distinct()], permissions, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        var units = (await org.FindAsync(OrgRecordKind.OrgUnit, [.. rows.Where(r => r.OrgUnitId is not null).Select(r => r.OrgUnitId!.Value).Distinct()], ct).ConfigureAwait(false)).ToDictionary(u => u.Id);
        var items = new List<object>();
        var changeable = new HashSet<Guid>();
        foreach (var r in rows)
        {
            var current = r.WithdrawnAt is null && r.EndedAt is null && newest.GetValueOrDefault(r.SeriesId) == r.VersionNo && r.ValidTo > today;
            var waiting = current && (await held.PendingAsync(TrailNames.AssignKind, r.SeriesId, ct).ConfigureAwait(false)).Count > 0;
            if (current)
            {
                changeable.UnionWith(members[r.Id]);
            }

            items.Add(Body(r, today, current, members[r.Id], units.GetValueOrDefault(r.OrgUnitId ?? Guid.Empty), waiting,
                current ? await _writer.WaitingAsync(r, today, ct).ConfigureAwait(false) : 0));
        }

        var policy = await TrailRows.PolicyAsync(db, company, ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            companyId = company,
            today,
            earliest = await EarliestAsync(company, today, ct).ConfigureAwait(false),
            approvalAbove = policy?.ApprovalAbove,
            truncated = rows.Count == Listed,
            items,
            people,
            numbers = await TrailPeople.NumbersAsync(db, scope, changeable, permissions, ct).ConfigureAwait(false), // everybody of the assignments that can be changed: `people` names the first ones only
        });
    }

    public async Task<PeopleResult> PreviewAsync(TrailAssignmentWrite write, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        var (plan, refusal) = await PlanAsync(write, null, ct).ConfigureAwait(false);
        if (plan is null)
        {
            return refusal!;
        }

        var (named, anyProtected, _) = await _writer.CountAsync(plan, actor.UserId, ct).ConfigureAwait(false);
        var inAll = await _writer.InAllAsync(plan, named, actor.UserId, await applier.TodayAsync(plan.CompanyId, clock.UtcNow, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        var (people, readable) = await _people.ListAsync(await _people.ReadableAsync([.. named.Select(p => p.Id)], permissions, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            validFrom = plan.ValidFrom,
            total = named.Count,
            notShown = named.Count - Math.Min(readable, TrailPeople.Shown),
            includesYou = named.Any(p => p.User == actor.UserId),
            includesProtected = anyProtected,
            inAll, // with the other assignments of the same person (R-3334)
            needsSecondPerson = TrailRules.NeedsSecondPerson(inAll, (await TrailRows.PolicyAsync(db, plan.CompanyId, ct).ConfigureAwait(false))?.ApprovalAbove, anyProtected),
            people,
        });
    }

    public async Task<PeopleResult> CreateAsync(TrailAssignmentWrite write, CancellationToken cancellationToken)
    {
        var (plan, refusal) = await PlanAsync(write, null, cancellationToken).ConfigureAwait(false);
        return plan is null ? refusal! : await WriteAsync(plan, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ChangeAsync(Guid id, TrailAssignmentWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        var ct = cancellationToken;
        var (row, refused) = await FindAsync(id, write.RowVersion, ct).ConfigureAwait(false);
        if (row is null)
        {
            return refused!;
        }

        var (plan, refusal) = await PlanAsync(write with { CompanyId = row.CompanyId }, row, ct).ConfigureAwait(false); // an assignment never moves to another company
        return plan is null ? refusal! : await WriteAsync(plan, ct).ConfigureAwait(false);
    }

    public async Task<PeopleResult> EndAsync(Guid id, TrailAssignmentEnd ending, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ending);
        var ct = cancellationToken;
        var (found, refused) = await FindAsync(id, ending.RowVersion, ct).ConfigureAwait(false);
        if (found is null)
        {
            return refused!;
        }

        var zone = await applier.ZoneAsync(found.CompanyId, ct).ConfigureAwait(false);
        return await SiteSupport.InTransactionAsync(db, async () =>
        {
            var now = clock.UtcNow;
            var today = await applier.TodayAsync(found.CompanyId, now, ct).ConfigureAwait(false);
            var (series, refusal) = await _writer.LockAsync(id, ending.RowVersion, today, ct).ConfigureAwait(false);
            if (refusal is not null)
            {
                return refusal;
            }

            var row = series.First(a => a.Id == id);
            if (await _writer.NamesUserAsync(series, actor.UserId, today, ct).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(TrailErrors.Own);
            }

            await _writer.EndNowAsync(series, today, zone, now, actor.UserId, ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: Body(row, today, false, [], null, false));
        }, TrailAssignmentWriter.Refusal, ct).ConfigureAwait(false);
    }

    /// <summary>Writes the plan now, or holds it for a second person (R-1933).</summary>
    private async Task<PeopleResult> WriteAsync(TrailAssignmentPlan plan, CancellationToken ct) => await SiteSupport.InTransactionAsync(db, async () =>
    {
        var now = clock.UtcNow;
        var today = await applier.TodayAsync(plan.CompanyId, now, ct).ConfigureAwait(false);
        await _writer.OneAtATimeAsync(plan.CompanyId, ct).ConfigureAwait(false);
        List<TrailAssignment> series = [];
        if (plan.BasedOn is { } id)
        {
            (series, var refusal) = await _writer.LockAsync(id, plan.BasedOnRowVersion, today, ct).ConfigureAwait(false);
            if (refusal is not null)
            {
                return refusal;
            }

            if (await _writer.NamesUserAsync(series, actor.UserId, today, ct).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(TrailErrors.Own);
            }
        }

        var (named, anyProtected, own) = await _writer.CountAsync(plan, actor.UserId, ct).ConfigureAwait(false);
        if (own is not null)
        {
            return own;
        }

        var inAll = await _writer.InAllAsync(plan, named, actor.UserId, today, ct).ConfigureAwait(false);
        if (TrailRules.NeedsSecondPerson(inAll, (await TrailRows.PolicyAsync(db, plan.CompanyId, ct).ConfigureAwait(false))?.ApprovalAbove, anyProtected))
        {
            var request = await held.SubmitAsync(new HeldChangeRequest(TrailNames.AssignKind, TrailAssignmentAccess.Scope.Resource, plan.SeriesId, JsonSerializer.Serialize(plan, JsonSerializerOptions.Web), plan.Reason),
                db.Database.CurrentTransaction!.GetDbTransaction(), ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Pending, Body: new { status = "pending", requestId = request, seriesId = plan.SeriesId, peopleCount = named.Count, inAll });
        }

        await _writer.MakeRoomAsync(series, plan.ValidFrom, now, actor.UserId, ct).ConfigureAwait(false);
        var row = await _writer.AddAsync(plan, series, named, actor.UserId, null, now, ct).ConfigureAwait(false);
        await _writer.CloseUncoveredAsync(plan.CompanyId, await applier.ZoneAsync(plan.CompanyId, ct).ConfigureAwait(false), now, actor.UserId, ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: Body(row, today, true, plan.EmploymentIds, null, false));
    }, TrailAssignmentWriter.Refusal, ct).ConfigureAwait(false);

    /// <summary>The request checked into a plan: the permission and company scope, exactly one target, the dates, the reason, and that everything named is the company's.</summary>
    private async Task<(TrailAssignmentPlan? Plan, PeopleResult? Refusal)> PlanAsync(TrailAssignmentWrite write, TrailAssignment? basedOn, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (await RefusedAsync(write.CompanyId, ct).ConfigureAwait(false) is { } refused)
        {
            return (null, refused);
        }

        var company = write.CompanyId!.Value;
        var now = clock.UtcNow;
        var today = await applier.TodayAsync(company, now, ct).ConfigureAwait(false);
        var errors = new Dictionary<string, string[]>(TrailRules.Dates(write.ValidFrom, write.ValidTo, await EarliestAsync(company, today, ct).ConfigureAwait(false)), StringComparer.Ordinal);
        var reason = write.Reason?.Trim() ?? string.Empty;
        if (reason.Length is 0 or > TrailRules.MaxReason)
        {
            errors["reason"] = [reason.Length == 0 ? TrailErrors.ReasonRequired : TrailErrors.ReasonTooLong];
        }

        var employees = (write.EmploymentIds ?? []).Distinct().ToList();
        JsonElement? rule = write.Rule is { ValueKind: JsonValueKind.Object } json ? json : null;
        var given = (employees.Count > 0 ? 1 : 0) + (rule is not null ? 1 : 0) + (write.OrgUnitId is not null ? 1 : 0);
        var fits = write.TargetKind switch
        {
            TrailTargets.Employees => employees.Count > 0,
            TrailTargets.Rule => rule is not null,
            TrailTargets.Unit => write.OrgUnitId is not null,
            _ => false,
        };
        if (given != 1 || !fits)
        {
            errors["targetKind"] = [TrailErrors.TargetInvalid];
        }
        else if (employees.Count > TrailRules.MaxMembers)
        {
            errors["employmentIds"] = [TrailErrors.TooManyEmployees];
        }
        else if (rule is { } r)
        {
            var (parsed, error) = PolicyRules.Parse(r, PolicyRules.Attributes);
            if (error is not null || parsed!.Conditions.Count == 0)
            {
                errors["rule"] = [error ?? TrailErrors.RuleEmpty]; // for chosen people and groups only, never everyone (R-1930)
            }
        }

        if (errors.Count > 0)
        {
            return (null, PeopleResult.Fields(errors));
        }

        var plan = new TrailAssignmentPlan(basedOn?.SeriesId ?? Guid.CreateVersion7(now), company, basedOn?.Id, basedOn?.RowVersion, write.TargetKind!, employees, rule, write.OrgUnitId,
            write.TargetKind == TrailTargets.Unit && write.IncludeSubUnits == true, write.ValidFrom!.Value, write.ValidTo!.Value, reason);
        errors = await _writer.TargetAsync(plan, ct).ConfigureAwait(false);
        if (employees.Count > 0)
        {
            var readable = await (await _people.ReadableAsync(employees, permissions, ct).ConfigureAwait(false)).Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false);
            if (readable.Count != employees.Count)
            {
                errors["employmentIds"] = [TrailErrors.EmployeeUnknown]; // somebody the maker may not read is answered like somebody who does not exist
            }

            if (errors.ContainsKey("employmentIds"))
            {
                // Whose number is in the way, as far as the maker may read them (R-2335), as for the protected list (R-2333).
                var inTheWay = readable.Except(await _writer.CurrentAsync(company, employees, ct).ConfigureAwait(false)).ToList();
                var numbers = await TrailPeople.NumbersAsync(db, scope, inTheWay, permissions, ct).ConfigureAwait(false);
                return (null, PeopleResult.Fields(errors) with { Extensions = new Dictionary<string, object?> { ["employees"] = numbers.Select(n => n.EmployeeNo) } });
            }
        }

        return errors.Count > 0 ? (null, PeopleResult.Fields(errors)) : (plan, null);
    }

    private Task<DateOnly> EarliestAsync(Guid company, DateOnly today, CancellationToken ct) => TrailCalendar.EarliestAsync(calendar, company, today, ct);

    private async Task<(TrailAssignment? Row, PeopleResult? Refusal)> FindAsync(Guid id, long? rowVersion, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(TrailPermissions.Assign, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        var row = await db.Set<TrailAssignment>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, TrailScopes.Assignments, "assign", Source, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound);
        }

        return rowVersion is null ? (null, PeopleResult.Invalid(SiteErrors.RowVersionRequired)) : rowVersion != row.RowVersion ? (null, PeopleResult.Conflict(SiteErrors.Concurrency)) : (row, null);
    }

    private async Task<PeopleResult?> RefusedAsync(Guid? companyId, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(TrailPermissions.Assign, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (companyId is not { } company)
        {
            return PeopleResult.Invalid(TrailErrors.CompanyRequired);
        }

        return await scope.AllowsAsync(TrailScopes.Probe(company), TrailScopes.Assignments, "assign", Source, ct).ConfigureAwait(false) ? null : PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
    }

    private static object Body(TrailAssignment r, DateOnly today, bool current, IEnumerable<Guid> employees, OrgRecord? unit, bool changeWaiting, int waitingPeople = 0) => new
    {
        id = r.Id,
        seriesId = r.SeriesId,
        versionNo = r.VersionNo,
        targetKind = r.TargetKind,
        employmentIds = employees,
        rule = r.Rule?.RootElement,
        orgUnitId = r.OrgUnitId,
        unitName = unit?.Name,
        includeSubUnits = r.IncludeSubUnits,
        peopleCount = r.PeopleCount,
        reason = r.Reason,
        validFrom = r.ValidFrom,
        validTo = r.ValidTo,
        endedAt = r.EndedAt,
        state = r.WithdrawnAt is not null ? "withdrawn" : r.EndedAt is not null || r.ValidTo <= today ? "ended" : r.ValidFrom > today ? "planned" : "active",
        current,
        changeWaiting,
        waitingPeople, // named by the rule or the unit since, and not recorded before a second person approves (R-3335)
        createdBy = r.CreatedBy,
        createdAt = r.CreatedAt,
        approvedBy = r.ApprovedBy,
        approvedAt = r.ApprovedAt,
        rowVersion = r.RowVersion,
    };
}

/// <summary>The earliest first day of an assignment: the company's next working day (R-1931).</summary>
internal static class TrailCalendar
{
    public static async Task<DateOnly> EarliestAsync(CaseCalendar calendar, Guid company, DateOnly today, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        var (off, holidays) = await calendar.DaysOffAsync(company, today, 366, ct).ConfigureAwait(false);
        return TrailRules.NextWorkingDay(today, off, holidays);
    }
}

/// <summary>
/// The second person's approval of a trail assignment (R-1932, R-1933, FR-XM-32). The kernel refuses the requester; this handler refuses an approver the assignment names, checks everything
/// again on the approval's transaction, counts the people again, and starts the assignment on the next working day when its first day has come.
/// </summary>
internal sealed class TrailAssignmentChangeHandler(IServiceProvider services, IDataScopeFilter scope, IClock clock, ICurrentActor actor) : IHeldChangeHandler
{
    /// <summary>Asked for when a change is handled, never when the handler is made: the kernel lists every handler before a customer is bound.</summary>
    private IOrgStructure Org => services.GetRequiredService<IOrgStructure>();

    public string Kind => TrailNames.AssignKind;

    public string ApprovePermission => TrailPermissions.Assign;

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        if (TrailHeld.Read<TrailAssignmentPlan>(change) is not { } plan)
        {
            return false;
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        return await scope.AllowsAsync(TrailScopes.Probe(plan.CompanyId), TrailScopes.Assignments, "assign", new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
    }

    public Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, false, cancellationToken);

    public Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, true, cancellationToken);

    /// <summary>Somebody the assignment covers, today or by the request, does not reject it either: they decide about it neither way (R-1997, also for trails).</summary>
    public async Task<HeldChangeProblem?> CheckRejectAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        if (TrailHeld.Read<TrailAssignmentPlan>(change) is not { } plan)
        {
            return null; // a request nobody can read any more may always be rejected
        }

        if (plan.Maker == actor.UserId)
        {
            return new HeldChangeProblem(TrailErrors.OwnApproval, Forbidden: true); // asked by the system for an assignment of theirs (R-3335)
        }

        var ct = cancellationToken;
        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        var writer = new TrailAssignmentWriter(db, Org);
        var today = await new EmploymentApplier(db, services.GetRequiredService<ISettings>(), PolicyResolver.For(db, services)).TodayAsync(plan.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        var series = await db.Set<TrailAssignment>().AsNoTracking().Where(a => a.SeriesId == plan.SeriesId).ToListAsync(ct).ConfigureAwait(false);
        var (people, _, _) = await writer.CountAsync(plan with { ValidFrom = plan.ValidFrom > today ? plan.ValidFrom : today }, plan.Maker ?? change.RequestedBy, ct).ConfigureAwait(false);
        return await OwnEmployment.AnyAsync(db, [.. people.Select(p => p.Id)], actor.UserId, ct).ConfigureAwait(false) || await writer.NamesUserAsync(series, actor.UserId, today, ct).ConfigureAwait(false)
            ? new HeldChangeProblem(TrailErrors.OwnApproval, Forbidden: true) : null;
    }

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        if (TrailHeld.Read<TrailAssignmentPlan>(change) is not { } plan)
        {
            return new HeldChangeDescription(null, []);
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var writer = new TrailAssignmentWriter(db, Org);
        var maker = plan.Maker ?? change.RequestedBy;
        var (people, anyProtected, _) = await writer.CountAsync(plan, maker, cancellationToken).ConfigureAwait(false);
        var today = await new EmploymentApplier(db, services.GetRequiredService<ISettings>(), PolicyResolver.For(db, services)).TodayAsync(plan.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var inAll = await writer.InAllAsync(plan, people, maker, today, cancellationToken).ConfigureAwait(false);
        var details = new List<HeldChangeDetail>();
        if (plan.BasedOn is { } before && await db.Set<TrailAssignment>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == before, cancellationToken).ConfigureAwait(false) is { } current)
        {
            // R-2151: a change of an assignment never reads like a new one.
            details.Add(new("hrm.trail.detail.changes", "date", Date: current.ValidFrom));
            details.Add(new("hrm.trail.detail.people_before", "text", Text: current.PeopleCount.ToString(CultureInfo.InvariantCulture)));
            if (plan.Maker is not null) // nobody typed this request: it says why it is there (R-3335)
            {
                details.Add(new("hrm.trail.detail.grown", "text", Text: (await writer.WaitingAsync(current, today, cancellationToken).ConfigureAwait(false)).ToString(CultureInfo.InvariantCulture)));
            }
        }

        details.Add(new("hrm.trail.detail.people", "text", Text: people.Count.ToString(CultureInfo.InvariantCulture)));
        if (inAll > people.Count)
        {
            details.Add(new("hrm.trail.detail.in_all", "text", Text: inAll.ToString(CultureInfo.InvariantCulture)));
        }

        if (anyProtected)
        {
            var guarded = await TrailRows.ProtectedAsync(db, (await TrailRows.PolicyAsync(db, plan.CompanyId, cancellationToken).ConfigureAwait(false))?.Id, cancellationToken).ConfigureAwait(false);
            var ids = people.Where(p => guarded.Contains(p.Id)).Select(p => p.Id).ToList();
            details.Add(new("hrm.trail.detail.protected", "items", Items: await NumbersAsync(db, ids, cancellationToken).ConfigureAwait(false)));
        }

        if (plan.TargetKind == TrailTargets.Employees)
        {
            details.Add(new("hrm.trail.detail.employees", "items", Items: await NumbersAsync(db, plan.EmploymentIds, cancellationToken).ConfigureAwait(false)));
        }
        else if (plan.Rule is { } json && PolicyRules.Parse(json, PolicyRules.Attributes).Rule is { } rule)
        {
            // R-2151: a rule goes on taking in people without another approval, so the second person reads what it says, in the words of the field journeys.
            var words = new FieldJourneyRuleWords(db, Org, services.GetRequiredService<ICustomFieldCatalog>(), services.GetRequiredService<Erp.Kernel.Contracts.Metadata.IOptionListReader>());
            details.AddRange((await words.LinesAsync(rule, cancellationToken).ConfigureAwait(false)).Select(l => new HeldChangeDetail(l.Label, "names", Names: l.Names)));
        }
        else if (plan.OrgUnitId is { } unit)
        {
            foreach (var record in await Org.FindAsync(OrgRecordKind.OrgUnit, [unit], cancellationToken).ConfigureAwait(false))
            {
                details.Add(new(plan.IncludeSubUnits ? "hrm.trail.detail.unit_and_below" : "hrm.trail.detail.unit", "names", Names: record.Name));
            }
        }

        details.Add(new("hrm.trail.detail.from", "date", Date: plan.ValidFrom));
        details.Add(new("hrm.trail.detail.last_day", "date", Date: plan.ValidTo.AddDays(-1)));
        return new HeldChangeDescription(null, details);
    }

    private static Task<List<string>> NumbersAsync(HrmDbContext db, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)).OrderBy(e => e.EmployeeNo).Select(e => e.EmployeeNo).ToListAsync(ct);

    private async Task<HeldChangeProblem?> RunAsync(HeldChange change, DbTransaction transaction, bool apply, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(transaction);
        if (TrailHeld.Read<TrailAssignmentPlan>(change) is not { } plan)
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        if (plan.Maker == actor.UserId)
        {
            return new HeldChangeProblem(TrailErrors.OwnApproval, Forbidden: true); // asked by the system for an assignment of theirs (R-3335)
        }

        var maker = plan.Maker ?? change.RequestedBy;

        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        var writer = new TrailAssignmentWriter(db, Org);
        var settings = services.GetRequiredService<ISettings>();
        var applier = new EmploymentApplier(db, settings, PolicyResolver.For(db, services));
        var now = clock.UtcNow;
        var today = await applier.TodayAsync(plan.CompanyId, now, ct).ConfigureAwait(false);
        var earliest = await TrailCalendar.EarliestAsync(new CaseCalendar(applier, settings, services.GetRequiredService<IHolidayCalendars>()), plan.CompanyId, today, ct).ConfigureAwait(false);
        plan = plan with { ValidFrom = TrailRules.StartAfterApproval(plan.ValidFrom, earliest) };
        if (plan.ValidTo <= plan.ValidFrom)
        {
            return new HeldChangeProblem(TrailErrors.TooLate);
        }

        List<TrailAssignment> series = [];
        if (plan.BasedOn is { } id)
        {
            (series, var refusal) = await writer.LockAsync(id, plan.BasedOnRowVersion, today, ct).ConfigureAwait(false);
            if (refusal is not null)
            {
                return TrailHeld.Problem(refusal);
            }

            if (await writer.NamesUserAsync(series, actor.UserId, today, ct).ConfigureAwait(false))
            {
                return new HeldChangeProblem(TrailErrors.OwnApproval, Forbidden: true);
            }
        }

        if ((await writer.TargetAsync(plan, ct).ConfigureAwait(false)).Values.FirstOrDefault() is { } invalid)
        {
            return new HeldChangeProblem(invalid[0]);
        }

        var (people, _, own) = await writer.CountAsync(plan, maker, ct).ConfigureAwait(false);
        if (own is not null)
        {
            return TrailHeld.Problem(own);
        }

        if (await OwnEmployment.AnyAsync(db, [.. people.Select(p => p.Id)], actor.UserId, ct).ConfigureAwait(false))
        {
            return new HeldChangeProblem(TrailErrors.OwnApproval, Forbidden: true);
        }

        if (!apply)
        {
            return null;
        }

        try
        {
            await writer.MakeRoomAsync(series, plan.ValidFrom, now, actor.UserId, ct).ConfigureAwait(false);
            await writer.AddAsync(plan, series, people, maker, actor.UserId, now, ct).ConfigureAwait(false);
            await writer.CloseUncoveredAsync(plan.CompanyId, await applier.ZoneAsync(plan.CompanyId, ct).ConfigureAwait(false), now, actor.UserId, ct).ConfigureAwait(false);
            return null;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg && TrailAssignmentWriter.Refusal(pg) is { } refused)
        {
            return TrailHeld.Problem(refused);
        }
    }
}
