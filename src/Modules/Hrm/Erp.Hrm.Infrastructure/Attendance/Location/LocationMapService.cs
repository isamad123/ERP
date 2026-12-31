using System.ComponentModel.DataAnnotations.Schema;
using System.Linq.Expressions;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Reports;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Attendance.Sites;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Reports.Executive;
using Erp.Kernel.Contracts.Geo;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Attendance.Location;

/// <summary>
/// The map of attendance events, the executive summary, the evidence of one punch and the acceptable-use acknowledgement (slice S1.64c Build items 13, 14 and 16;
/// FR-HRM-ATT-67 to -73, -75, -76, ROL-03, WSP-30, PRV-11; R-971, R-973 to R-976).
/// <list type="bullet">
/// <item><c>hrm.location_map.read</c> with its data scope shows event points of the people it covers placed at their site, with the verdict, the exception state and
/// whether the punch was sent later; never a position, a distance or a grid cell (ATT-72). One day answers every punch; a range answers one point per person, day and
/// site, so nobody's movements can be drawn (ATT-74 is Won't).</item>
/// <item><c>hrm.location_evidence.read</c> (HR Admin only in the baseline) adds positions, gridded by default or exact when asked, and the evidence of one punch; first the
/// viewer acknowledges the acceptable-use text, and while <c>hrm.att.evidence_purpose_required</c> is on says why. Every such answer is written to the access log with
/// what it covered and the purpose.</item>
/// <item>The permission alone never opens a position (S1.81c, R-1929): the field rules of the roles that grant it are asked too, person by person. The grid cell is class
/// personal and the exact position class restricted, as the data design says: a role that masks personal fields (the four roles of R-534) sees neither, and one that shows
/// personal but hides restricted fields sees the grid only.</item>
/// <item>The executive summary counts per site only and needs its own permission and the switch <c>hrm.att.map_executive_enabled</c> (MD-17).</item>
/// </list>
/// A position or a grid cell is never written to a log or an error.
/// </summary>
internal sealed class LocationMapService(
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
    EmploymentApplier applier,
    AttendanceSettingReader settings,
    ISettings kernelSettings) : ILocationMapService
{
    public const string CompanyRequired = "errors.hrm.location.company_required";
    public const string ExecutiveOff = "errors.hrm.location.executive_off";
    public const string UseVersionInvalid = "errors.hrm.location.use_version";
    public const string LanguageInvalid = "errors.hrm.location.use_language";

    /// <summary>The field whose rules decide whether a role shows a position at all (class personal).</summary>
    private const string GridField = "grid_cell";

    /// <summary>The field whose rules decide whether a role shows an exact position (class restricted); asked beside <see cref="GridField"/>, never instead of it.</summary>
    private const string ExactField = "position";

    /// <summary>
    /// The evidence fields with the sealed position beside them. The generated catalogue leaves encrypted columns out, so the position gets its entry here with the class the
    /// data design gives it: a rule for <c>class:restricted</c> then reaches it (review S1.81c M1).
    /// </summary>
    internal static readonly FieldCatalog PositionFields = new(LocationEvidenceAccess.Fields.Resource, [.. LocationEvidenceAccess.Fields.DesignFields, new FieldInfo(ExactField, "Position", "restricted")]);

    private static readonly string[] Current = ["pre_joining", "active", "on_notice", "separated"];

    /// <summary>The map viewer's data scope (resource <c>hrm.location_map</c>, action <c>read</c>), on the employment.</summary>
    private static readonly ScopeTarget<Employment> MapScope = EmploymentTarget("hrm.location_map");

    /// <summary>The evidence reader's data scope (resource <c>hrm.location_evidence</c>, action <c>read</c>), on the employment.</summary>
    internal static readonly ScopeTarget<Employment> EvidenceScope = EmploymentTarget("hrm.location_evidence");

    /// <summary>The evidence rows of phone punches; S1.67a keeps task events' positions in the same table (subject <c>task_event</c>), never shown here.</summary>
    internal const string AttendanceSubject = "attendance_event";

    private DbContextScopeSource Source => new(db);

    public Task<PeopleResult> MapAsync(LocationMapQuery query, CancellationToken cancellationToken) => MapCoreAsync(query, "view", cancellationToken);

    /// <summary>The map's points for the export engine (export type <c>hrm.location_points</c>): the same checks, the access-log row says <c>export</c>.</summary>
    internal Task<PeopleResult> ExportAsync(LocationMapQuery query, CancellationToken cancellationToken) => MapCoreAsync(query, "export", cancellationToken);

    private async Task<PeopleResult> MapCoreAsync(LocationMapQuery query, string action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var ct = cancellationToken;
        if (query.CompanyId is not { } company)
        {
            return PeopleResult.Invalid(CompanyRequired);
        }

        if (!await permissions.HasPermissionAsync(LocationPermissions.MapRead, ct).ConfigureAwait(false)
            || !await caller.CoversCompanyAsync(LocationPermissions.MapRead, company, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var today = await applier.TodayAsync(company, clock.UtcNow, ct).ConfigureAwait(false);
        var (from, to, oneDay, rangeError) = LocationMapRules.Range(query.Date, query.From, query.To, today);
        if (rangeError is not null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { [query.Date is not null ? "date" : "to"] = [rangeError] });
        }

        var evidence = await EvidenceAllowedAsync(company, ct).ConfigureAwait(false);
        var (precision, precisionError) = LocationMapRules.PrecisionFor(query.Precision, evidence);
        var exactAllowed = evidence && await ExactAllowedAsync(company, ct).ConfigureAwait(false);
        if (precisionError is null && precision == LocationMapRules.PrecisionExact && !exactAllowed)
        {
            precisionError = LocationMapRules.EvidencePermission; // R-1929: the grid only, for a role that hides restricted fields
        }

        if (precisionError == LocationMapRules.EvidencePermission)
        {
            return PeopleResult.Forbidden(precisionError);
        }

        if (precisionError is not null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["precision"] = [precisionError] });
        }

        string? purpose = null;
        if (precision != LocationMapRules.PrecisionSite)
        {
            var gate = await GateAsync(company, query.Purpose, ct).ConfigureAwait(false);
            if (gate.Refusal is not null)
            {
                return gate.Refusal;
            }

            purpose = gate.Purpose;
        }

        // Positions are shown only for people both the map grant and the evidence grant cover.
        var people = await scope.ApplyAsync(db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == company && Current.Contains(e.Status)), MapScope, "read", Source, ct).ConfigureAwait(false);
        if (precision != LocationMapRules.PrecisionSite)
        {
            people = (await scope.ApplyAsync(people, EvidenceScope, "read", Source, ct).ConfigureAwait(false)).Where(await ShownAsync(GridField, ct).ConfigureAwait(false));
            if (precision == LocationMapRules.PrecisionExact)
            {
                people = people.Where(await ShownAsync(ExactField, ct).ConfigureAwait(false));
            }
        }

        if (query.EmploymentId is { } one)
        {
            people = people.Where(e => e.Id == one);
        }

        if (query.UnitId is { } unit)
        {
            people = people.Where(e => db.Set<EmploymentAssignment>().Any(a => a.EmploymentId == e.Id && a.OrgUnitId == unit && a.ValidFrom <= to && (a.ValidTo == null || a.ValidTo > from)));
        }

        var ids = people.Select(e => e.Id);
        var rows = await Points(company, from, to, oneDay).Where(r => ids.Contains(r.EmploymentId))
            .Where(r => query.SiteId == null || r.SiteId == query.SiteId)
            .OrderBy(r => r.EventDate).ThenBy(r => r.CapturedAt).ThenBy(r => r.EventId)
            .Take(LocationMapRules.MaxPoints + 1).ToListAsync(ct).ConfigureAwait(false);
        var truncated = rows.Count > LocationMapRules.MaxPoints;
        if (truncated)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        var positions = precision == LocationMapRules.PrecisionExact ? await PositionsAsync(rows, from, to, ct).ConfigureAwait(false) : [];
        var shown = 0;
        var points = rows.Select(r =>
        {
            GeoPoint? at = null;
            string? cell = null;
            if (precision == LocationMapRules.PrecisionExact && positions.TryGetValue(r.EventId, out var exact))
            {
                at = exact;
            }
            else if (precision == LocationMapRules.PrecisionGrid && LocationMapRules.CellPoint(r.GridCell) is { } centre)
            {
                at = centre;
                cell = r.GridCell;
            }

            if (at is not null)
            {
                shown++;
            }

            var withEvidence = precision != LocationMapRules.PrecisionSite;
            return new
            {
                eventId = r.EventId,
                employmentId = r.EmploymentId,
                employeeNo = r.EmployeeNo,
                workDate = r.EventDate,
                capturedAt = r.CapturedAt,
                direction = r.Direction,
                result = r.Result,
                atFieldDuty = r.AtFieldDuty,
                siteId = r.SiteId,
                syncedLater = r.NetworkStatus == "offline",
                exception = r.ExceptionId is { } x ? new { id = x, kind = r.ExceptionKind, status = r.ExceptionStatus } : null,
                distanceM = withEvidence ? r.DistanceM : null,
                latitude = at?.Latitude,
                longitude = at?.Longitude,
                accuracyM = withEvidence && precision == LocationMapRules.PrecisionExact && at is not null ? r.AccuracyM : null,
                cell,
            };
        }).ToList();

        if (shown > 0)
        {
            await accessLog.RecordAsync("hrm.location_evidence", null, [precision == LocationMapRules.PrecisionExact ? "position" : "grid_cell"], action, shown, purpose,
                LocationMapRules.ViewScope(company, from, to, query.SiteId, query.UnitId, query.EmploymentId, precision!), ct).ConfigureAwait(false);
        }

        var siteIds = rows.Where(r => r.SiteId is not null).Select(r => r.SiteId!.Value).Union(query.SiteId is { } wanted ? [wanted] : []).Distinct().ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            companyId = company,
            from,
            to,
            oneDay,
            precision,
            evidence,
            exact = exactAllowed,
            truncated,
            sites = await SitesAsync(company, siteIds, to, ct).ConfigureAwait(false),
            map = await TilesAsync(ct).ConfigureAwait(false),
            counts = new
            {
                points = points.Count,
                people = rows.Select(r => r.EmploymentId).Distinct().Count(),
                inside = rows.Count(r => r.Result == "inside"),
                outside = rows.Count(r => r.Result == "outside" && !r.AtFieldDuty),
                atFieldDuty = rows.Count(r => r.AtFieldDuty),
                exceptions = rows.Count(r => r.ExceptionId is not null),
                openExceptions = rows.Count(r => r.ExceptionStatus == "open"),
                syncedLater = rows.Count(r => r.NetworkStatus == "offline"),
            },
            points,
        });
    }

    public async Task<PeopleResult> SummaryAsync(Guid? companyId, DateOnly? day, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (companyId is not { } company)
        {
            return PeopleResult.Invalid(CompanyRequired);
        }

        if (!await permissions.HasPermissionAsync(LocationPermissions.MapExecutive, ct).ConfigureAwait(false)
            || !await caller.CoversCompanyAsync(LocationPermissions.MapExecutive, company, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (!await settings.BoolAsync(HrmSettingKeys.HrmAttMapExecutiveEnabled, company, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(ExecutiveOff); // MD-17: off until the customer switches it on
        }

        var date = day ?? await applier.TodayAsync(company, clock.UtcNow, ct).ConfigureAwait(false);
        var counts = await db.Set<LocationEvidence>().AsNoTracking().Where(v => v.CompanyId == company && v.EventDate == date && v.SubjectKind == AttendanceSubject)
            .GroupBy(v => v.SiteId)
            .Select(g => new
            {
                SiteId = g.Key,
                Punches = g.Count(),
                People = g.Select(v => v.EmploymentId).Distinct().Count(),
                Inside = g.Count(v => v.Result == "inside"),
                Outside = g.Count(v => v.Result == "outside" && !v.AtFieldDuty),
                AtFieldDuty = g.Count(v => v.AtFieldDuty),
                Exceptions = g.Count(v => db.Set<AttendanceException>().Any(x => x.EventId == v.EventId && x.EventDate == v.EventDate)),
                SentLater = g.Count(v => v.NetworkStatus == "offline"),
            }).ToListAsync(ct).ConfigureAwait(false);
        var siteIds = counts.Where(c => c.SiteId is not null).Select(c => c.SiteId!.Value).ToList();
        // A place where fewer people checked in than the company's smallest group shows no count, whoever asks and from whichever page (R-1400, R-3949).
        var floor = ExecutiveRules.Floor(await settings.IntAsync(HrmSettingKeys.HrmExecMinGroupSize, company, 0, ct).ConfigureAwait(false));
        return new PeopleResult(PeopleOutcome.Done, Body: ExecutiveIndicatorService.FloorSites(new
        {
            companyId = company,
            date,
            sites = await SitesAsync(company, siteIds, date, ct).ConfigureAwait(false),
            bySite = counts.OrderBy(c => c.SiteId).Select(c => new
            {
                siteId = c.SiteId, punches = c.Punches, people = c.People, inside = c.Inside, outside = c.Outside, atFieldDuty = c.AtFieldDuty, exceptions = c.Exceptions, sentLater = c.SentLater,
            }),
        }, floor));
    }

    public async Task<PeopleResult> EvidenceAsync(Guid eventId, LocationEvidenceQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(LocationPermissions.EvidenceRead, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        // A task event's evidence (S1.67a, subject task_event) has its own permission (hrm.tasks.view_evidence): this reader shows phone punches only.
        var v = await db.Set<LocationEvidence>().AsNoTracking().FirstOrDefaultAsync(x => x.EventId == eventId && x.SubjectKind == AttendanceSubject, ct).ConfigureAwait(false);
        var person = v is null ? null : await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == v.EmploymentId, ct).ConfigureAwait(false);
        if (v is null || person is null || !await caller.CoversCompanyAsync(LocationPermissions.EvidenceRead, v.CompanyId, ct).ConfigureAwait(false)
            || !await scope.AllowsAsync(person, EvidenceScope, "read", Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var (grid, exact) = await ShownOfAsync(person.Id, ct).ConfigureAwait(false);
        if (!grid)
        {
            return PeopleResult.Forbidden(); // R-1929: the role that covers this person hides personal fields
        }

        var gate = await GateAsync(v.CompanyId, query.Purpose, ct).ConfigureAwait(false);
        if (gate.Refusal is not null)
        {
            return gate.Refusal;
        }

        var punch = await db.Set<AttendanceEvent>().AsNoTracking().Where(e => e.Id == v.EventId && e.EventDate == v.EventDate)
            .Select(e => new { e.Direction, e.IsDuplicate, e.LocationResult, e.DistanceBand }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var exception = await db.Set<AttendanceException>().AsNoTracking().Where(x => x.EventId == v.EventId && x.EventDate == v.EventDate)
            .Select(x => new { x.Id, x.Kind, x.Status, x.Severity, x.Route, x.DistanceM, x.DecidedAt }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        GeoPoint? position = null;
        if (exact && v.Position is { } sealedPosition)
        {
            position = LocationEvidenceCodec.Open(sealedPosition, await keys.GetAsync(ct).ConfigureAwait(false));
        }

        var fields = new List<string>();
        if (position is not null)
        {
            fields.Add("position");
        }

        if (v.GridCell is not null)
        {
            fields.Add("grid_cell");
        }

        if (v.Reason is not null)
        {
            fields.Add("reason");
        }

        if (fields.Count > 0)
        {
            await accessLog.RecordAsync("hrm.location_evidence", v.EventId, fields, "view", 1, gate.Purpose,
                LocationMapRules.ViewScope(v.CompanyId, v.EventDate, v.EventDate, v.SiteId, null, v.EmploymentId, exact ? LocationMapRules.PrecisionExact : LocationMapRules.PrecisionGrid), ct).ConfigureAwait(false);
        }

        using var flags = JsonDocument.Parse(v.RiskFlags.RootElement.GetRawText());
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            eventId = v.EventId,
            employmentId = v.EmploymentId,
            employeeNo = person.EmployeeNo,
            workDate = v.EventDate,
            capturedAt = v.CapturedAt,
            deviceTime = v.DeviceTime,
            receivedAt = v.ReceivedAt,
            direction = punch?.Direction,
            duplicate = punch?.IsDuplicate,
            locationStatus = v.LocationStatus,
            result = v.Result,
            atFieldDuty = v.AtFieldDuty,
            mode = v.Mode,
            policyVersionId = v.PolicyVersionId,
            siteId = v.SiteId,
            fenceId = v.FenceId,
            distanceM = v.DistanceM,
            distanceBand = punch?.DistanceBand,
            networkStatus = v.NetworkStatus,
            syncedLater = v.NetworkStatus == "offline",
            platform = v.Platform,
            appVersion = v.AppVersion,
            riskFlags = flags.RootElement.Clone(),
            reason = v.Reason,
            position = position is null ? null : new { latitude = position.Latitude, longitude = position.Longitude, accuracyM = v.AccuracyM },
            positionHidden = !exact, // the role hides restricted fields: says so, instead of looking like a position that was not kept
            cell = v.GridCell,
            retentionUntil = v.RetentionUntil,
            purgedAt = v.PurgedAt,
            purgeReason = v.PurgeReason,
            exception = exception is null ? null : new
            {
                id = exception.Id, kind = exception.Kind, status = exception.Status, severity = exception.Severity, review = exception.Route, distanceM = exception.DistanceM,
                decidedAt = exception.DecidedAt,
            },
        });
    }

    public async Task<PeopleResult> UseAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LocationPermissions.EvidenceRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<LocationUseAcknowledgement>().AsNoTracking()
            .Where(a => a.UserId == actor.UserId && a.TextVersion == LocationMapRules.UseTextVersion).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            version = LocationMapRules.UseTextVersion,
            titleKey = "hrm.location.use.title",
            bodyKey = "hrm.location.use.body",
            acknowledged = row is not null,
            acknowledgedAt = row?.AcknowledgedAt,
        });
    }

    public async Task<PeopleResult> AcknowledgeUseAsync(LocationUseAcknowledge acknowledge, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(acknowledge);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(LocationPermissions.EvidenceRead, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (acknowledge.Version != LocationMapRules.UseTextVersion)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["version"] = [UseVersionInvalid] });
        }

        var language = string.IsNullOrEmpty(acknowledge.Language) ? "en" : acknowledge.Language;
        if (language.Length is < 2 or > 3 || !language.All(char.IsAsciiLetterLower))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["language"] = [LanguageInvalid] });
        }

        var now = clock.UtcNow;
        var written = await db.Database.ExecuteSqlInterpolatedAsync($"""
            insert into hrm.location_use_acknowledgements (id, user_id, text_version, language, acknowledged_at, created_at, created_by)
            values ({Guid.CreateVersion7(now)}, {actor.UserId}, {LocationMapRules.UseTextVersion}, {language}, {now}, {now}, {actor.UserId})
            on conflict (user_id, text_version) do nothing
            """, ct).ConfigureAwait(false);
        var row = await db.Set<LocationUseAcknowledgement>().AsNoTracking()
            .FirstAsync(a => a.UserId == actor.UserId && a.TextVersion == LocationMapRules.UseTextVersion, ct).ConfigureAwait(false);
        return new PeopleResult(written > 0 ? PeopleOutcome.Created : PeopleOutcome.Done, Body: new { version = row.TextVersion, acknowledged = true, acknowledgedAt = row.AcknowledgedAt });
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// Whether the caller holds the evidence permission for the company through a role whose field rules show the grid cell (a map then shows the people its scope also covers,
    /// <see cref="ShownAsync"/>).
    /// </summary>
    internal async Task<bool> EvidenceAllowedAsync(Guid? company, CancellationToken ct) =>
        await permissions.HasPermissionAsync(LocationPermissions.EvidenceRead, ct).ConfigureAwait(false)
        && await caller.CoversCompanyAsync(LocationPermissions.EvidenceRead, company, ct).ConfigureAwait(false)
        && (await fields.ForAsync(PositionFields, "read", company, ct).ConfigureAwait(false)).Of(GridField) >= FieldAccessLevel.ReadOnly;

    /// <summary><see cref="EvidenceAllowedAsync"/> for exact positions: the role's field rules also show restricted fields (review S1.81c M1).</summary>
    internal async Task<bool> ExactAllowedAsync(Guid? company, CancellationToken ct) =>
        await EvidenceAllowedAsync(company, ct).ConfigureAwait(false)
        && (await fields.ForAsync(PositionFields, "read", company, ct).ConfigureAwait(false)).Of(ExactField) >= FieldAccessLevel.ReadOnly;

    /// <summary>
    /// The people for whom the caller's roles show a field of the evidence (S1.81c, R-1929), judged person by person by the roles whose data scope covers them, as every other
    /// classed field (review R-534 H1). An exact position needs <see cref="GridField"/> and <see cref="ExactField"/>.
    /// </summary>
    private async Task<Expression<Func<Employment, bool>>> ShownAsync(string field, CancellationToken ct) =>
        (await fields.PlanAsync(PositionFields, EvidenceScope, "read", Source, ct).ConfigureAwait(false)).RowsWhere(field, FieldAccessLevel.ReadOnly);

    /// <summary>What the roles that cover one person show of their positions: the grid cell, and the exact position (never without the grid). For the journeys of S1.81a too.</summary>
    internal async Task<(bool Grid, bool Exact)> ShownOfAsync(Guid employmentId, CancellationToken ct)
    {
        var person = db.Set<Employment>().AsNoTracking().Where(e => e.Id == employmentId);
        var grid = await person.AnyAsync(await ShownAsync(GridField, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        return (grid, grid && await person.AnyAsync(await ShownAsync(ExactField, ct).ConfigureAwait(false), ct).ConfigureAwait(false));
    }

    /// <summary>The acceptable-use acknowledgement first (409 with the version to acknowledge), then the purpose while the company asks for one (R-975, R-976).</summary>
    internal async Task<(string? Purpose, PeopleResult? Refusal)> GateAsync(Guid company, string? typed, CancellationToken ct)
    {
        var acknowledged = await db.Set<LocationUseAcknowledgement>().AsNoTracking()
            .AnyAsync(a => a.UserId == actor.UserId && a.TextVersion == LocationMapRules.UseTextVersion, ct).ConfigureAwait(false);
        if (!acknowledged)
        {
            return (null, PeopleResult.Conflict(LocationMapRules.UseNotAcknowledged, new Dictionary<string, object?> { ["version"] = LocationMapRules.UseTextVersion }));
        }

        var required = await settings.BoolAsync(HrmSettingKeys.HrmAttEvidencePurposeRequired, company, ct).ConfigureAwait(false);
        var (purpose, error) = LocationMapRules.Purpose(typed, required);
        return error is null ? (purpose, null) : (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["purpose"] = [error] }));
    }

    private IQueryable<MapRow> Points(Guid company, DateOnly from, DateOnly to, bool oneDay) => oneDay
        ? db.Database.SqlQuery<MapRow>($"""
            select v.event_id, v.event_date, v.employment_id, v.captured_at, v.site_id, v.result, v.at_field_duty, v.distance_m, v.network_status, v.grid_cell, v.accuracy_m,
                   e.direction, m.employee_no, x.id as exception_id, x.kind as exception_kind, x.status as exception_status
            from hrm.location_evidence v
            join hrm.attendance_events e on e.id = v.event_id and e.event_date = v.event_date
            join hrm.employments m on m.id = v.employment_id
            left join hrm.attendance_exceptions x on x.event_id = v.event_id and x.event_date = v.event_date
            where v.company_id = {company} and v.event_date between {from} and {to}
            """)
        // A range is one point per person, day and site (the first punch there): never a sequence of positions (FR-HRM-ATT-74 is Won't, R-971).
        : db.Database.SqlQuery<MapRow>($"""
            select distinct on (v.employment_id, v.event_date, v.site_id)
                   v.event_id, v.event_date, v.employment_id, v.captured_at, v.site_id, v.result, v.at_field_duty, v.distance_m, v.network_status, v.grid_cell, v.accuracy_m,
                   e.direction, m.employee_no, x.id as exception_id, x.kind as exception_kind, x.status as exception_status
            from hrm.location_evidence v
            join hrm.attendance_events e on e.id = v.event_id and e.event_date = v.event_date
            join hrm.employments m on m.id = v.employment_id
            left join hrm.attendance_exceptions x on x.event_id = v.event_id and x.event_date = v.event_date
            where v.company_id = {company} and v.event_date between {from} and {to}
            order by v.employment_id, v.event_date, v.site_id, v.captured_at, v.event_id
            """);

    private async Task<Dictionary<Guid, GeoPoint>> PositionsAsync(List<MapRow> rows, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var ids = rows.Select(r => r.EventId).ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var enc = await keys.GetAsync(ct).ConfigureAwait(false);
        var found = await db.Set<LocationEvidence>().AsNoTracking().Where(v => v.EventDate >= from && v.EventDate <= to && ids.Contains(v.EventId) && v.Position != null)
            .Select(v => new { v.EventId, v.Position }).ToListAsync(ct).ConfigureAwait(false);
        return found.ToDictionary(v => v.EventId, v => LocationEvidenceCodec.Open(v.Position!, enc));
    }

    /// <summary>The sites on the map with their names and a marker at the centre of the first boundary in force on the day (a workplace, not a person, R-974).</summary>
    internal async Task<List<object>> SitesAsync(Guid company, List<Guid> siteIds, DateOnly day, CancellationToken ct)
    {
        if (siteIds.Count == 0)
        {
            return [];
        }

        var sites = await db.Set<AttendanceSite>().AsNoTracking().Where(s => s.CompanyId == company && siteIds.Contains(s.Id)).ToListAsync(ct).ConfigureAwait(false);
        var fences = await db.Set<GeoFence>().AsNoTracking().Where(f => siteIds.Contains(f.SiteId)).ToListAsync(ct).ConfigureAwait(false);
        var names = (await org.FindAsync(OrgRecordKind.Location, [.. sites.Select(s => s.LocationId).Distinct()], ct).ConfigureAwait(false)).ToDictionary(r => r.Id);
        var enc = await keys.GetAsync(ct).ConfigureAwait(false);
        var answer = new List<object>();
        foreach (var site in sites.OrderBy(s => s.Id))
        {
            var mine = fences.Where(f => f.SiteId == site.Id).ToList();
            var first = SiteRules.InForce(mine.Select(SiteSupport.Version), day).Select(v => mine.First(f => f.Id == v.Id)).OrderBy(f => f.FenceNo).FirstOrDefault();
            GeoPoint? centre = null;
            if (first is not null)
            {
                var c = GeoRulesRing.Centre(FenceGeometry.Open(first, enc));
                centre = new GeoPoint(Math.Round(c.Latitude, 4, MidpointRounding.AwayFromZero), Math.Round(c.Longitude, 4, MidpointRounding.AwayFromZero));
            }

            answer.Add(new
            {
                siteId = site.Id,
                locationId = site.LocationId,
                code = names.TryGetValue(site.LocationId, out var n) ? n.Code : null,
                name = n?.Name,
                status = site.Status,
                centre = centre is null ? null : new { latitude = centre.Latitude, longitude = centre.Longitude },
            });
        }

        return answer;
    }

    /// <summary>The customer's map tile source (kernel settings <c>cfg.map.*</c>, R-803): empty means the plain grid.</summary>
    internal async Task<object> TilesAsync(CancellationToken ct)
    {
        var url = (await kernelSettings.GetAsync("cfg.map.tile_url", SettingContext.Customer, ct).ConfigureAwait(false)).Value;
        var attribution = (await kernelSettings.GetAsync("cfg.map.tile_attribution", SettingContext.Customer, ct).ConfigureAwait(false)).Value;
        return new
        {
            tileUrl = url.ValueKind == JsonValueKind.String && url.GetString() is { Length: > 0 } u ? u : null,
            attribution = attribution.ValueKind == JsonValueKind.String && attribution.GetString() is { Length: > 0 } a ? a : null,
        };
    }

    internal static ScopeTarget<Employment> EmploymentTarget(string resource) => new(
        resource,
        new Dictionary<ScopeDimension, Expression<Func<Employment, Guid?>>>
        {
            [ScopeDimension.Company] = e => e.CompanyId,
            [ScopeDimension.Employment] = e => e.Id,
        },
        new Dictionary<string, Expression<Func<Employment, string?>>>());

    internal sealed class MapRow
    {
        [Column("event_id")] public Guid EventId { get; set; }
        [Column("event_date")] public DateOnly EventDate { get; set; }
        [Column("employment_id")] public Guid EmploymentId { get; set; }
        [Column("captured_at")] public DateTimeOffset CapturedAt { get; set; }
        [Column("site_id")] public Guid? SiteId { get; set; }
        [Column("result")] public string Result { get; set; } = string.Empty;
        [Column("at_field_duty")] public bool AtFieldDuty { get; set; }
        [Column("distance_m")] public decimal? DistanceM { get; set; }
        [Column("network_status")] public string NetworkStatus { get; set; } = string.Empty;
        [Column("grid_cell")] public string? GridCell { get; set; }
        [Column("accuracy_m")] public decimal? AccuracyM { get; set; }
        [Column("direction")] public string Direction { get; set; } = string.Empty;
        [Column("employee_no")] public string EmployeeNo { get; set; } = string.Empty;
        [Column("exception_id")] public Guid? ExceptionId { get; set; }
        [Column("exception_kind")] public string? ExceptionKind { get; set; }
        [Column("exception_status")] public string? ExceptionStatus { get; set; }
    }
}
