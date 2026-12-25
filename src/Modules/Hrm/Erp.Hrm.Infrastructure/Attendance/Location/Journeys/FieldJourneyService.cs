using System.ComponentModel.DataAnnotations.Schema;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Tasks;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Geo;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Attendance.Location.Journeys;

/// <summary>
/// The field journey of one person (slice S1.81a; CR-199 Part A, R-1919 to R-1925): the evidence rows of phone punches and task events on the days an assignment covers the person, in time
/// order. No line, distance or time between stops is worked out. A viewer of <c>hrm.field_journeys.read</c> gets time, verdict, site and task; positions (gridded or exact) need
/// <c>hrm.location_evidence.read</c> for that person, the acceptable-use acknowledgement and the purpose, exactly as on the S1.64c map. Every look at somebody else's journey is written to the
/// access log, also when it found nothing. A position or a grid cell is never written to a log or an error.
/// </summary>
internal sealed class FieldJourneyService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    ICallerAccess caller,
    IDataScopeFilter scope,
    IFieldAccess fields,
    IFieldEncryptorProvider keys,
    ISensitiveAccessLog accessLog,
    IOrgStructure org,
    ILicensedFeatures licences,
    EmploymentApplier applier,
    LocationMapService map) : IFieldJourneyService
{
    /// <summary>The viewer's data scope (resource <c>hrm.field_journeys</c>, action <c>read</c>), on the employment.</summary>
    private static readonly ScopeTarget<Employment> JourneyScope = LocationMapService.EmploymentTarget("hrm.field_journeys");

    /// <summary>Whose tasks the viewer may read (a stop then names the task by its title).</summary>
    private static readonly ScopeTarget<Employment> TaskScope = LocationMapService.EmploymentTarget("hrm.tasks");

    private const string TasksRead = "hrm.tasks.read";

    private readonly FieldJourneyCoverage _coverage = new(db, org);

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> JourneyAsync(FieldJourneyQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(LocationPermissions.JourneysRead, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (query.EmploymentId is not { } id)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentId"] = [FieldJourneyRules.EmploymentRequired] });
        }

        var person = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == id && FieldJourneyCoverage.Shown.Contains(e.Status), ct).ConfigureAwait(false);
        if (person is null || !await caller.CoversCompanyAsync(LocationPermissions.JourneysRead, person.CompanyId, ct).ConfigureAwait(false)
            || !await scope.AllowsAsync(person, JourneyScope, "read", Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var today = await applier.TodayAsync(person.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        var (from, to, _, rangeError) = LocationMapRules.Range(query.Date, query.From, query.To, today);
        if (rangeError is not null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { [query.Date is not null ? "date" : "to"] = [rangeError] });
        }

        // Positions only for a person the evidence grant covers too, and only through a role whose own field rules show one (S1.81c, R-1929).
        var evidence = await map.EvidenceAllowedAsync(person.CompanyId, ct).ConfigureAwait(false)
            && await scope.AllowsAsync(person, LocationMapService.EvidenceScope, "read", Source, ct).ConfigureAwait(false)
            && await PositionShownAsync(person, ct).ConfigureAwait(false);
        var (precision, precisionError) = LocationMapRules.PrecisionFor(query.Precision, evidence);
        if (precisionError is not null)
        {
            return precisionError == LocationMapRules.EvidencePermission ? PeopleResult.Forbidden(precisionError)
                : PeopleResult.Fields(new Dictionary<string, string[]> { ["precision"] = [precisionError] });
        }

        string? purpose = null;
        if (precision != LocationMapRules.PrecisionSite)
        {
            var gate = await map.GateAsync(person.CompanyId, query.Purpose, ct).ConfigureAwait(false);
            if (gate.Refusal is not null)
            {
                return gate.Refusal;
            }

            purpose = gate.Purpose;
        }

        var days = await _coverage.DaysAsync(person, from, to, today, ct).ConfigureAwait(false);
        var (stops, truncated) = await StopsAsync(person.Id, days, ct).ConfigureAwait(false);
        var titles = await permissions.HasPermissionAsync(TasksRead, ct).ConfigureAwait(false) && await scope.AllowsAsync(person, TaskScope, "read", Source, ct).ConfigureAwait(false);
        var positions = precision == LocationMapRules.PrecisionExact ? await PositionsAsync(stops, ct).ConfigureAwait(false) : [];

        // R-1922: recorded before it is answered, whatever it shows and however little.
        await accessLog.RecordAsync("hrm.location_evidence", null,
            [precision == LocationMapRules.PrecisionExact ? "position" : precision == LocationMapRules.PrecisionGrid ? "grid_cell" : "result"], "view", stops.Count, purpose,
            LocationMapRules.ViewScope(person.CompanyId, from, to, null, null, person.Id, precision!) + ";view=journey", ct).ConfigureAwait(false);

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            companyId = person.CompanyId,
            employmentId = person.Id,
            employeeNo = person.EmployeeNo,
            from,
            to,
            precision,
            evidence,
            truncated,
            days = Days(from, to, days),
            sites = await map.SitesAsync(person.CompanyId, SitesOf(stops), to, ct).ConfigureAwait(false),
            map = await map.TilesAsync(ct).ConfigureAwait(false),
            stops = stops.Select(s => Stop(s, precision!, positions, titles)),
        });
    }

    public async Task<PeopleResult> PeopleAsync(Guid? companyId, DateOnly? day, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (companyId is not { } company)
        {
            return PeopleResult.Invalid(LocationMapService.CompanyRequired);
        }

        if (!await permissions.HasPermissionAsync(LocationPermissions.JourneysRead, ct).ConfigureAwait(false)
            || !await caller.CoversCompanyAsync(LocationPermissions.JourneysRead, company, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var today = await applier.TodayAsync(company, clock.UtcNow, ct).ConfigureAwait(false);
        var wanted = day ?? today;
        var covered = await _coverage.PeopleAsync(company, wanted, today, ct).ConfigureAwait(false);
        var visible = await scope.ApplyAsync(db.Set<Employment>().AsNoTracking().Where(e => covered.Contains(e.Id)), JourneyScope, "read", Source, ct).ConfigureAwait(false);
        var (people, total) = await new FieldJourneyPeople(db, scope, fields, accessLog, org).ListAsync(visible, ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { companyId = company, date = wanted, total, people });
    }

    public async Task<PeopleResult> MineAsync(Guid? companyId, DateOnly? day, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(AttendancePermissions.Punch, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = await db.Set<Employment>().AsNoTracking()
            .Where(e => e.UserRef == actor.UserId && FieldJourneyCoverage.Current.Contains(e.Status) && (companyId == null || e.CompanyId == companyId))
            .OrderBy(e => e.EmployeeNo).Take(2).ToListAsync(ct).ConfigureAwait(false);
        if (own.Count != 1)
        {
            return PeopleResult.Invalid(own.Count == 0 ? AttendanceCaptureService.NoEmployment : AttendanceCaptureService.CompanyRequired);
        }

        var person = own[0];
        var today = await applier.TodayAsync(person.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        var wanted = day ?? today;
        var (covered, until) = await _coverage.OnAsync(person, wanted, today, ct).ConfigureAwait(false);
        var (stops, truncated) = await StopsAsync(person.Id, covered ? [wanted] : [], ct).ConfigureAwait(false);
        var positions = await PositionsAsync(stops, ct).ConfigureAwait(false);
        if (positions.Count > 0)
        {
            await accessLog.RecordAsync("hrm.location_evidence", null, ["position"], "view", positions.Count, ct).ConfigureAwait(false); // as for one's own locations (S1.64b)
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = person.Id,
            date = wanted,
            assigned = covered,
            assignedUntil = until?.AddDays(-1), // the last day, as a person reads it
            truncated,
            sites = await NamesAsync(SitesOf(stops), ct).ConfigureAwait(false),
            stops = stops.Select(s => Stop(s, LocationMapRules.PrecisionExact, positions, titles: true)),
        });
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Whether the roles that cover this person show a grid cell: the permission alone opens no position for a role that masks personal fields (R-1929).</summary>
    private async Task<bool> PositionShownAsync(Employment person, CancellationToken ct)
    {
        var plan = await fields.PlanAsync(LocationEvidenceAccess.Fields, LocationMapService.EvidenceScope, "read", Source, ct).ConfigureAwait(false);
        return (await plan.ResolveAsync([person], Source, ct).ConfigureAwait(false))[0].Of("grid_cell") >= FieldAccessLevel.ReadOnly;
    }

    private static object Stop(StopRow s, string precision, Dictionary<Guid, GeoPoint> positions, bool titles)
    {
        var at = precision == LocationMapRules.PrecisionExact ? positions.GetValueOrDefault(s.EventId) : precision == LocationMapRules.PrecisionGrid ? LocationMapRules.CellPoint(s.GridCell) : null;
        var withEvidence = precision != LocationMapRules.PrecisionSite;
        return new
        {
            eventId = s.EventId,
            kind = s.TaskId is null ? "punch" : "task",
            @event = s.TaskId is null ? s.Direction : s.TaskEventKind,
            workDate = s.EventDate,
            capturedAt = s.CapturedAt,
            result = s.Result,
            siteId = s.SiteId,
            syncedLater = s.NetworkStatus == "offline",
            taskNo = s.TaskNo,
            taskTitle = titles ? s.TaskTitle : null,
            distanceM = withEvidence ? s.DistanceM : null,
            latitude = at?.Latitude,
            longitude = at?.Longitude,
            accuracyM = precision == LocationMapRules.PrecisionExact && at is not null ? s.AccuracyM : null,
            cell = precision == LocationMapRules.PrecisionGrid && at is not null ? s.GridCell : null,
        };
    }

    private static List<object> Days(DateOnly from, DateOnly to, HashSet<DateOnly> covered)
    {
        var days = new List<object>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            days.Add(new { date = day, assigned = covered.Contains(day) });
        }

        return days;
    }

    private static List<Guid> SitesOf(List<StopRow> stops) => [.. stops.Where(s => s.SiteId is not null).Select(s => s.SiteId!.Value).Distinct()];

    /// <summary>The stops of the covered days in time order, at most <see cref="LocationMapRules.MaxPoints"/>; task stops only while field tasks are licensed (R-1919).</summary>
    private async Task<(List<StopRow> Stops, bool Truncated)> StopsAsync(Guid employmentId, HashSet<DateOnly> days, CancellationToken ct)
    {
        if (days.Count == 0)
        {
            return ([], false);
        }

        var tasks = await licences.IsLicensedAsync(TaskNames.Entitlement, ct).ConfigureAwait(false);
        var wanted = days.ToArray();
        var rows = await db.Database.SqlQuery<StopRow>($"""
            select v.event_id, v.event_date, v.captured_at, v.site_id, v.result, v.distance_m, v.network_status, v.grid_cell, v.accuracy_m, v.task_id, v.task_event_kind,
                   e.direction, t.task_no, t.title as task_title
            from hrm.location_evidence v
            left join hrm.attendance_events e on v.subject_kind = 'attendance_event' and e.id = v.event_id and e.event_date = v.event_date
            left join hrm.tasks t on t.id = v.task_id
            where v.employment_id = {employmentId} and v.event_date = any({wanted}) and ({tasks} or v.subject_kind = 'attendance_event')
            """).OrderBy(r => r.CapturedAt).ThenBy(r => r.EventId).Take(LocationMapRules.MaxPoints + 1).ToListAsync(ct).ConfigureAwait(false);
        var truncated = rows.Count > LocationMapRules.MaxPoints;
        if (truncated)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        return (rows, truncated);
    }

    private async Task<Dictionary<Guid, GeoPoint>> PositionsAsync(List<StopRow> stops, CancellationToken ct)
    {
        if (stops.Count == 0)
        {
            return [];
        }

        var ids = stops.Select(s => s.EventId).ToList();
        var (first, last) = (stops.Min(s => s.EventDate), stops.Max(s => s.EventDate));
        var enc = await keys.GetAsync(ct).ConfigureAwait(false);
        var kept = await db.Set<LocationEvidence>().AsNoTracking().Where(v => v.EventDate >= first && v.EventDate <= last && ids.Contains(v.EventId) && v.Position != null)
            .Select(v => new { v.EventId, v.Position }).ToListAsync(ct).ConfigureAwait(false);
        return kept.ToDictionary(v => v.EventId, v => LocationEvidenceCodec.Open(v.Position!, enc));
    }

    /// <summary>The names of the sites of one's own stops; no boundary and no centre.</summary>
    private async Task<IEnumerable<object>> NamesAsync(List<Guid> siteIds, CancellationToken ct)
    {
        var sites = siteIds.Count == 0 ? [] : await db.Set<AttendanceSite>().AsNoTracking().Where(s => siteIds.Contains(s.Id)).Select(s => new { s.Id, s.LocationId }).ToListAsync(ct).ConfigureAwait(false);
        var names = (await org.FindAsync(OrgRecordKind.Location, [.. sites.Select(s => s.LocationId).Distinct()], ct).ConfigureAwait(false)).ToDictionary(r => r.Id);
        return sites.OrderBy(s => s.Id).Select(s => new { siteId = s.Id, code = names.GetValueOrDefault(s.LocationId)?.Code, name = names.GetValueOrDefault(s.LocationId)?.Name });
    }

    internal sealed class StopRow
    {
        [Column("event_id")] public Guid EventId { get; set; }
        [Column("event_date")] public DateOnly EventDate { get; set; }
        [Column("captured_at")] public DateTimeOffset CapturedAt { get; set; }
        [Column("site_id")] public Guid? SiteId { get; set; }
        [Column("result")] public string Result { get; set; } = string.Empty;
        [Column("distance_m")] public decimal? DistanceM { get; set; }
        [Column("network_status")] public string NetworkStatus { get; set; } = string.Empty;
        [Column("grid_cell")] public string? GridCell { get; set; }
        [Column("accuracy_m")] public decimal? AccuracyM { get; set; }
        [Column("task_id")] public Guid? TaskId { get; set; }
        [Column("task_event_kind")] public string? TaskEventKind { get; set; }
        [Column("direction")] public string? Direction { get; set; }
        [Column("task_no")] public string? TaskNo { get; set; }
        [Column("task_title")] public string? TaskTitle { get; set; }
    }
}
