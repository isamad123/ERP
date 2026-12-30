using System.Globalization;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Trails;
using Erp.Hrm.Contracts.Trails;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Attendance.Location;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Privacy;
using Erp.Kernel.Contracts.Geo;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Trails;

/// <summary>
/// Looking at trails (slice S1.81b, CR-199 Part B section 4; R-1941, R-1942).
/// <list type="bullet">
/// <item>The person: their own day, at once, with their own positions.</item>
/// <item>A supervisor (<c>hrm.trails.read_team</c>): what the company's trail rules show their role (R-1949): when recording ran and when not, the route, the time at each place; of the people who
/// report to them, or of everybody below them when the rules say so, today and on the day of the trail (R-2155); at most seven days, and never why nothing was recorded. A role without a line
/// in the rules sees nothing. The shipped start is the line manager, direct reports, all three.</item>
/// <item>HR (<c>hrm.trails.read_person</c>): one person and one day with positions, after the acceptable use of trails and with a purpose, always.</item>
/// </list>
/// Nobody but the person sees a session that runs or whose display delay has not passed, nor a position past its last day that the purge has not reached yet (R-2153; HR while a legal hold keeps
/// it). Every look at somebody else is in the access log before it is answered, also one that found nothing. A
/// position is never written to a log or an error.
/// </summary>
internal sealed class TrailViews(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    ICallerAccess caller,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ICallerRoles callerRoles,
    IFieldEncryptorProvider keys,
    IGeoService geo,
    PrivacyPlanner planner,
    ISensitiveAccessLog accessLog,
    IOrgStructure org,
    EmploymentApplier applier,
    LocationMapService map) : ITrailViews
{
    private const string Resource = "hrm.trail_points";
    private const int MaxPurpose = 500;

    /// <summary>
    /// The position as a field: class restricted, as the data design gives it (R-1929, R-1948). The resource is the permission's own, so the field rules asked are those of the roles that grant
    /// <c>hrm.trails.read_person</c>.
    /// </summary>
    internal static readonly FieldCatalog PositionFields = new("hrm.trails", [new FieldInfo("position", "Position", "restricted")]);

    private DbContextScopeSource Source => new(db);

    /// <summary>
    /// Whether a role of the caller that grants HR's look also shows restricted fields (R-1948, the rule of R-1929): the permission alone never opens a position.
    /// </summary>
    internal async Task<bool> PositionsShownAsync(Guid? companyId, CancellationToken ct) =>
        await permissions.HasPermissionAsync(TrailPermissions.Read, ct).ConfigureAwait(false) && await caller.CoversCompanyAsync(TrailPermissions.Read, companyId, ct).ConfigureAwait(false)
        && (await fields.ForAsync(PositionFields, "read_person", companyId, ct).ConfigureAwait(false)).Of("position") >= FieldAccessLevel.ReadOnly;

    public async Task<PeopleResult> MineAsync(Guid? companyId, DateOnly? day, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        var (person, failure) = await TrailOwn.EmploymentAsync(db, permissions, actor, companyId, ct).ConfigureAwait(false);
        if (person is null)
        {
            return failure!;
        }

        var wanted = day ?? await applier.TodayAsync(person.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        var sessions = await SessionsAsync(person.Id, wanted, wanted, null, false, ct).ConfigureAwait(false);
        var positions = sessions.Sum(s => s.Points.Count);
        if (positions > 0)
        {
            await accessLog.RecordAsync(Resource, null, ["position"], "view", positions, ct).ConfigureAwait(false); // as for one's own punches (S1.64b)
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { employmentId = person.Id, date = wanted, sessions = sessions.Select(Full), map = await map.TilesAsync(ct).ConfigureAwait(false) });
    }

    public async Task<PeopleResult> TeamAsync(TrailTeamQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(TrailPermissions.ReadTeam, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (query.EmploymentId is not { } id)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentId"] = [TrailErrors.EmploymentRequired] });
        }

        // R-1949: the viewer's roles that cover this person, each with its own data scope, and the lines the company's rules have for them.
        var person = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == id && TrailRows.Shown.Contains(e.Status), ct).ConfigureAwait(false);
        var policy = person is null ? null : await TrailRows.PolicyAsync(db, person.CompanyId, ct).ConfigureAwait(false);
        if (person is null || policy is null)
        {
            return PeopleResult.NotFound;
        }

        var today = await applier.TodayAsync(person.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        var reporting = new TrailReporting(db, actor.UserId);
        var viewers = TrailWhoSees.Of(policy);
        var held = await RolesOfAsync(person.Id, ct).ConfigureAwait(false);
        var level = held.Count == 0 ? null : await reporting.LevelAsync(person.Id, today, ct).ConfigureAwait(false);
        var may = TrailViewerRules.Sight(held, level, viewers, viewers);
        if (!may.Any)
        {
            return PeopleResult.NotFound; // nobody above them in a role that sees trails: like somebody who does not exist, whatever the role's data scope says
        }

        var from = query.From ?? query.To ?? today;
        var to = query.To ?? query.From ?? today;
        if (to < from || to.DayNumber - from.DayNumber >= TrailRules.MaxTeamDays)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["to"] = [to < from ? TrailErrors.RangeOrder : TrailErrors.RangeTooLong] });
        }

        var purpose = string.IsNullOrWhiteSpace(query.Purpose) ? null : query.Purpose.Trim();
        if (purpose is { Length: > MaxPurpose })
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["purpose"] = [TrailErrors.PurposeTooLong] });
        }

        var shown = new List<(Session Session, TrailSight Sight)>();
        var levels = new Dictionary<DateOnly, int?>();
        foreach (var session in await SessionsAsync(person.Id, from, to, clock.UtcNow, false, ct).ConfigureAwait(false))
        {
            if (!levels.TryGetValue(session.Row.SessionDate, out var then))
            {
                levels[session.Row.SessionDate] = then = await reporting.LevelAsync(person.Id, session.Row.SessionDate, ct).ConfigureAwait(false);
            }

            // R-2155: below the viewer today and on the day of the trail; and never more than the rules it was recorded under said.
            var sight = TrailViewerRules.Sight(held, then is { } day ? Math.Max(day, level!.Value) : null, viewers, session.Viewers);
            if (sight.Any)
            {
                shown.Add((session, sight));
            }
        }

        var seen = shown.Aggregate(default(TrailSight), (all, s) => all.With(s.Sight));
        await accessLog.RecordAsync(Resource, null, (seen.Any ? seen : may).Names, "view", shown.Sum(s => s.Session.Points.Count), purpose, ViewScope(person, from, to, "trail_team"), ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = person.Id,
            employeeNo = person.EmployeeNo,
            from,
            to,
            shows = new { periods = may.Periods, route = may.Route, times = may.Times },
            map = await map.TilesAsync(ct).ConfigureAwait(false),
            sessions = shown.Select(s => Supervised(s.Session, s.Sight)),
        });
    }

    /// <summary>
    /// A session as a supervisor's role sees it: a part that is not shown is not in the answer at all. The session's id is part of when it ran, because an id tells the time it was made.
    /// </summary>
    private Dictionary<string, object?> Supervised(Session s, TrailSight sight)
    {
        var body = new Dictionary<string, object?>(StringComparer.Ordinal) { ["date"] = s.Row.SessionDate };
        if (sight.Periods)
        {
            (body["sessionId"], body["openedAt"], body["closedAt"]) = (s.Row.Id, s.Row.OpenedAt, s.End);
            body["gaps"] = Joined(s.Gaps).Select(g => new { from = g.From, to = g.To }); // R-1939: never why, for any kind
        }

        if (sight.Route)
        {
            var (points, breaks) = (s.Points.Select(p => (p.At, p.Position)), s.Gaps.Select(g => g.Span).ToList());
            var line = sight.Times ? TrailPointRules.Line(points, breaks) : TrailPointRules.Route(points, breaks, geo.Distance);
            body["line"] = line.Select(stretch => stretch.Select(p => new[] { p.Latitude, p.Longitude }));
        }

        if (sight.Times)
        {
            body["places"] = s.Points.Select(p => (p.At, Place: TrailPointRules.Rounded(p.Position))).Select(p => new { at = p.At, place = new[] { p.Place.Latitude, p.Place.Longitude } });
        }

        return body;
    }

    /// <summary>The codes of the caller's roles that grant the supervisor's look and whose own data scope covers the person.</summary>
    private async Task<IReadOnlyList<string>> RolesOfAsync(Guid employment, CancellationToken ct)
    {
        var codes = new List<string>();
        foreach (var role in await callerRoles.GrantingAsync(TrailScopes.People, "read_team", Source, ct).ConfigureAwait(false))
        {
            var row = db.Set<Employment>().AsNoTracking().Where(e => e.Id == employment);
            if (await (role.Covers is null ? row : row.Where(role.Covers)).AnyAsync(ct).ConfigureAwait(false))
            {
                codes.Add(role.Code);
            }
        }

        return codes;
    }

    /// <summary>The employments of a supervisor's list: for each of their roles with a line in the rules, those the role covers and the line reaches.</summary>
    private async Task<IQueryable<Employment>> SupervisedAsync(IQueryable<Employment> covered, Guid company, DateOnly today, CancellationToken ct)
    {
        var viewers = await TrailRows.PolicyAsync(db, company, ct).ConfigureAwait(false) is { } policy ? TrailWhoSees.Of(policy) : [];
        var (direct, below) = await new TrailReporting(db, actor.UserId).PeopleAsync(today, viewers.Any(v => v.Reach == TrailReach.Below), ct).ConfigureAwait(false);
        var ids = new HashSet<Guid>();
        foreach (var role in await callerRoles.GrantingAsync(TrailScopes.People, "read_team", Source, ct).ConfigureAwait(false))
        {
            if (viewers.FirstOrDefault(v => v.Role == role.Code) is { } line)
            {
                var reached = line.Reach == TrailReach.Below ? below : direct;
                var rows = covered.Where(e => reached.Contains(e.Id));
                ids.UnionWith(await (role.Covers is null ? rows : rows.Where(role.Covers)).Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false));
            }
        }

        return covered.Where(e => ids.Contains(e.Id));
    }

    public Task<PeopleResult> PersonAsync(TrailDayQuery query, CancellationToken cancellationToken) => DayAsync(query, "view", cancellationToken);

    /// <summary>The same day for the export engine (type <c>hrm.trail_day</c>, R-1943): the same checks, the access-log row says <c>export</c> and carries the case.</summary>
    internal Task<PeopleResult> ExportAsync(TrailDayQuery query, CancellationToken cancellationToken) => DayAsync(query, "export", cancellationToken);

    private async Task<PeopleResult> DayAsync(TrailDayQuery query, string action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(TrailPermissions.Read, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (query.EmploymentId is null)
        {
            errors["employmentId"] = [TrailErrors.EmploymentRequired];
        }

        if (query.Date is null)
        {
            errors["date"] = [TrailErrors.DateRequired];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var (id, day) = (query.EmploymentId!.Value, query.Date!.Value);
        var person = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == id && TrailRows.Shown.Contains(e.Status), ct).ConfigureAwait(false);
        if (person is null || !await caller.CoversCompanyAsync(TrailPermissions.Read, person.CompanyId, ct).ConfigureAwait(false)
            || !await scope.AllowsAsync(person, TrailScopes.People, "read_person", Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        // R-1948: judged for this person, by the roles whose data scope covers them, as every other classed field (review R-534 H1).
        var shown = (await fields.PlanAsync(PositionFields, TrailScopes.People, "read_person", Source, ct).ConfigureAwait(false)).RowsWhere("position", FieldAccessLevel.ReadOnly);
        if (!await db.Set<Employment>().AsNoTracking().Where(e => e.Id == person.Id).Where(shown).AnyAsync(ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (!await db.Set<TrailUseAcknowledgement>().AsNoTracking().AnyAsync(a => a.UserId == actor.UserId && a.TextVersion == TrailRules.UseTextVersion, ct).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(TrailErrors.UseNotAcknowledged, new Dictionary<string, object?> { ["version"] = TrailRules.UseTextVersion });
        }

        var purpose = query.Purpose?.Trim() ?? string.Empty;
        if (purpose.Length is 0 or > MaxPurpose)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["purpose"] = [purpose.Length == 0 ? TrailErrors.PurposeRequired : TrailErrors.PurposeTooLong] });
        }

        var sessions = await SessionsAsync(person.Id, day, day, clock.UtcNow, true, ct).ConfigureAwait(false);
        await accessLog.RecordAsync(Resource, null, ["position"], action, sessions.Sum(s => s.Points.Count), purpose, ViewScope(person, day, day, "trail"), ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = person.Id,
            employeeNo = person.EmployeeNo,
            date = day,
            map = await map.TilesAsync(ct).ConfigureAwait(false),
            sessions = sessions.Select(Full),
        });
    }

    public async Task<PeopleResult> PeopleAsync(Guid? companyId, DateOnly? day, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (companyId is not { } company)
        {
            return PeopleResult.Invalid(TrailErrors.CompanyRequired);
        }

        // Whoever may read or assign sees the people of that right's scope; a supervisor those the company's rules let their role see (R-1949).
        string? action = null;
        foreach (var (permission, name) in new[] { (TrailPermissions.Read, "read_person"), (TrailPermissions.Assign, "assign"), (TrailPermissions.ReadTeam, "read_team") })
        {
            if (await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false) && await caller.CoversCompanyAsync(permission, company, ct).ConfigureAwait(false))
            {
                action = name;
                break;
            }
        }

        if (action is null)
        {
            return PeopleResult.Forbidden();
        }

        var today = await applier.TodayAsync(company, clock.UtcNow, ct).ConfigureAwait(false);
        var wanted = day ?? today;
        var covered = await new TrailCoverage(db, org).PeopleAsync(company, wanted, await applier.ZoneAsync(company, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        var rows = db.Set<Employment>().AsNoTracking().Where(e => covered.Contains(e.Id));
        var visible = action == "read_team" ? await SupervisedAsync(rows, company, today, ct).ConfigureAwait(false)
            : await scope.ApplyAsync(rows, TrailScopes.People, action, Source, ct).ConfigureAwait(false);

        // The answer to the notice in force, as a word (R-1936): no answer to it means the person has not been asked or has not answered.
        var version = await db.Set<TrailNotice>().AsNoTracking().Where(n => n.CompanyId == company && n.Status == "published").Select(n => (int?)n.VersionNo).MaxAsync(ct).ConfigureAwait(false);
        var answers = await db.Set<TrailAcknowledgement>().AsNoTracking().Where(a => a.CompanyId == company && a.VersionNo == version && covered.Contains(a.EmploymentId))
            .Select(a => new { a.Id, a.EmploymentId, a.Decision, a.DecidedAt }).ToListAsync(ct).ConfigureAwait(false);
        var states = covered.ToDictionary(e => e, _ => "not_answered");
        foreach (var answer in answers.OrderBy(a => a.DecidedAt).ThenBy(a => a.Id))
        {
            states[answer.EmploymentId] = answer.Decision;
        }

        var (people, total) = await new TrailPeople(db, scope, fields, accessLog, org).ListAsync(visible, ct, states).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { companyId = company, date = wanted, total, people });
    }

    public async Task<PeopleResult> UseAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(TrailPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var at = await db.Set<TrailUseAcknowledgement>().AsNoTracking().Where(a => a.UserId == actor.UserId && a.TextVersion == TrailRules.UseTextVersion)
            .Select(a => (DateTimeOffset?)a.AcknowledgedAt).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { version = TrailRules.UseTextVersion, titleKey = "hrm.trail.use.title", bodyKey = "hrm.trail.use.body", acknowledged = at is not null, acknowledgedAt = at });
    }

    public async Task<PeopleResult> AcknowledgeUseAsync(TrailUseAcknowledge acknowledge, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(acknowledge);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(TrailPermissions.Read, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var language = string.IsNullOrEmpty(acknowledge.Language) ? "en" : acknowledge.Language;
        if (acknowledge.Version != TrailRules.UseTextVersion || language.Length is < 2 or > 3 || !language.All(char.IsAsciiLetterLower))
        {
            return acknowledge.Version != TrailRules.UseTextVersion ? PeopleResult.Fields(new Dictionary<string, string[]> { ["version"] = [TrailErrors.UseVersion] })
                : PeopleResult.Fields(new Dictionary<string, string[]> { ["language"] = [TrailErrors.LanguageInvalid] });
        }

        var now = clock.UtcNow;
        var written = await db.Database.ExecuteSqlInterpolatedAsync($"""
            insert into hrm.trail_use_acknowledgements (id, user_id, text_version, language, acknowledged_at, created_at, created_by)
            values ({Guid.CreateVersion7(now)}, {actor.UserId}, {TrailRules.UseTextVersion}, {language}, {now}, {now}, {actor.UserId})
            on conflict (user_id, text_version) do nothing
            """, ct).ConfigureAwait(false);
        return new PeopleResult(written > 0 ? PeopleOutcome.Created : PeopleOutcome.Done, Body: new { version = TrailRules.UseTextVersion, acknowledged = true });
    }

    // ------------------------------------------------------------------ helpers

    private sealed record Seen(DateTimeOffset At, GeoPoint Position, decimal AccuracyM, bool Mock, bool Risk);

    private sealed record Session(TrailSession Row, DateTimeOffset? End, IReadOnlyList<Seen> Points, IReadOnlyList<(string Kind, TrailSpan Span)> Gaps, IReadOnlyList<TrailViewer> Viewers);

    /// <summary>
    /// The sessions of a person in a range with their kept points, breaks and gaps in time order. <paramref name="othersAt"/> is the time of a look by somebody else: then a session that runs, or
    /// ended less than its display delay ago, is left out as if it were not there, and so is a position past its last day; <paramref name="held"/> keeps it for HR when the person's records are
    /// on legal hold.
    /// </summary>
    private async Task<List<Session>> SessionsAsync(Guid employmentId, DateOnly from, DateOnly to, DateTimeOffset? othersAt, bool held, CancellationToken ct)
    {
        var rows = await db.Set<TrailSession>().AsNoTracking().Where(s => s.EmploymentId == employmentId && s.SessionDate >= from && s.SessionDate <= to).OrderBy(s => s.OpenedAt).ToListAsync(ct).ConfigureAwait(false);
        var policies = rows.Select(r => r.PolicyId).Distinct().ToList();
        var under = await db.Set<TrailPolicy>().AsNoTracking().Where(p => policies.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct).ConfigureAwait(false);
        var now = othersAt ?? clock.UtcNow;
        Func<TrailPoint, bool> kept = _ => true;
        if (othersAt is not null && rows.Count > 0)
        {
            // The longer of the delay the session ran under and today's; the shorter of the days kept then and now.
            var current = (await TrailRows.PolicyAsync(db, rows[0].CompanyId, ct).ConfigureAwait(false))!;
            rows.RemoveAll(r => !TrailRules.Shown(r.ClosedAt, r.MustCloseAt, Math.Max(under[r.PolicyId].DisplayDelayMinutes, current.DisplayDelayMinutes), now));
            var today = await applier.TodayAsync(current.CompanyId, now, ct).ConfigureAwait(false);
            kept = p => TrailRules.Kept(p.SessionDate, p.RetentionUntil, current.RetentionDays, today);
        }

        var ids = rows.Select(r => r.Id).ToList();
        var gaps = (await db.Set<TrailGap>().AsNoTracking().Where(g => ids.Contains(g.SessionId)).ToListAsync(ct).ConfigureAwait(false)).ToLookup(g => g.SessionId);
        var stored = (await db.Set<TrailPoint>().AsNoTracking().Where(p => ids.Contains(p.SessionId) && p.SessionDate >= from && p.SessionDate <= to && p.Position != null).ToListAsync(ct).ConfigureAwait(false));
        if (stored.Exists(p => !kept(p)) && !(held && (await LocationEvidencePurgeJob.HeldAsync(db, planner, [employmentId], actor.UserId, ct).ConfigureAwait(false)).Count > 0))
        {
            stored.RemoveAll(p => !kept(p)); // R-2153: the purge has not reached them yet
        }

        var points = stored.ToLookup(p => p.SessionId);
        var enc = points.Count > 0 ? await keys.GetAsync(ct).ConfigureAwait(false) : null;
        var sessions = new List<Session>();
        foreach (var row in rows)
        {
            var breaks = await TrailRows.BreaksAsync(db, row, ct).ConfigureAwait(false);
            sessions.Add(new Session(row, TrailRules.Over(row.ClosedAt, row.MustCloseAt, now),
                [.. points[row.Id].OrderBy(p => p.CapturedAt).Select(p => new Seen(p.CapturedAt, TrailPositionCodec.Open(p.Position!, enc!), p.AccuracyM, p.MockReported, p.DeviceRisk))],
                [.. breaks.Select(b => ("break", b)).Concat(gaps[row.Id].Select(g => (g.Kind, new TrailSpan(g.FromAt, g.ToAt)))).OrderBy(g => g.Item2.From)], TrailWhoSees.Of(under[row.PolicyId])));
        }

        return sessions;
    }

    /// <summary>Gaps that touch or overlap as one, so their number and edges tell nothing about their kinds.</summary>
    private static List<TrailSpan> Joined(IEnumerable<(string Kind, TrailSpan Span)> gaps)
    {
        var joined = new List<TrailSpan>();
        foreach (var span in gaps.Select(g => g.Span).OrderBy(s => s.From))
        {
            if (joined.Count > 0 && span.From <= joined[^1].To)
            {
                joined[^1] = joined[^1] with { To = span.To > joined[^1].To ? span.To : joined[^1].To };
            }
            else
            {
                joined.Add(span);
            }
        }

        return joined;
    }

    private static object Full(Session s) => new
    {
        sessionId = s.Row.Id,
        openedAt = s.Row.OpenedAt,
        closedAt = s.End,
        closeReason = s.Row.CloseReason ?? (s.End is null ? null : s.Row.MustCloseReason),
        forgotten = s.Row.Forgotten,
        pointsCount = s.Row.PointsCount,
        refusedCount = s.Row.RefusedCount,
        points = s.Points.Select(p => new { capturedAt = p.At, latitude = p.Position.Latitude, longitude = p.Position.Longitude, accuracyM = p.AccuracyM, mock = p.Mock, deviceRisk = p.Risk }),
        gaps = s.Gaps.Select(g => new { kind = g.Kind, from = g.Span.From, to = g.Span.To }),
    };

    private static string ViewScope(Employment person, DateOnly from, DateOnly to, string view) =>
        string.Create(CultureInfo.InvariantCulture, $"company={person.CompanyId:D};from={from:yyyy-MM-dd};to={to:yyyy-MM-dd};employment={person.Id:D};view={view}");
}
