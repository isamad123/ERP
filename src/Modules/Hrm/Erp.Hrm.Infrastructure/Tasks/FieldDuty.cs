using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts.Tasks;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Geo;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Tasks;

/// <summary>
/// Field-duty assignments (slice S1.67a Build item 9; FR-HRM-ATT-39, FR-XM-32, R-1006): a dated assignment of an employee to attendance sites and optionally an area (a
/// point and radius, sealed), made by a holder of <c>hrm.field_duty_assignments.manage</c> within scope (HR, and since G25 line managers for their direct team, R-3780), never for
/// themselves; cancelled with a reason, never deleted. An approved request for field duty that names a place makes one too (<see cref="FromRequest"/>, R-3786).
/// </summary>
internal sealed class FieldDutyService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldEncryptorProvider keys,
    ICallerAccess caller,
    IOrgStructure org) : IFieldDutyService
{
    public const string Invalid = "errors.hrm.field_duty.invalid";
    public const string SitesInvalid = "errors.hrm.field_duty.sites_invalid";
    public const string Own = "errors.hrm.field_duty.own";
    public const string NotActive = "errors.hrm.field_duty.not_active";

    private static readonly string[] Current = ["active", "on_notice", "pre_joining"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(Guid? employmentId, Guid? companyId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(TaskPermissions.FieldDutyRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var rows = await scope.ApplyAsync(db.Set<FieldDutyAssignment>().AsNoTracking(), FieldDutyAssignmentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        if (employmentId is { } e)
        {
            rows = rows.Where(r => r.EmploymentId == e);
        }

        if (companyId is { } c)
        {
            rows = rows.Where(r => r.CompanyId == c);
        }

        var list = await rows.OrderByDescending(r => r.ValidFrom).Take(500).ToListAsync(cancellationToken).ConfigureAwait(false);
        var named = list.SelectMany(r => r.SiteIds.Deserialize<List<Guid>>() ?? []).Distinct().ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = list.Select(Body), sites = await FieldDutySites.OfAsync(db, org, db.Set<AttendanceSite>().Where(s => named.Contains(s.Id)), cancellationToken).ConfigureAwait(false) });
    }

    /// <summary>The names of a company's sites for the form (G25): asked with the right to enter field duty there, so a manager needs no right to read sites and their boundaries.</summary>
    public async Task<PeopleResult> SitesAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        if (companyId is not { } company || !await caller.CoversCompanyAsync(TaskPermissions.FieldDutyManage, company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { sites = await FieldDutySites.OfAsync(db, org, FieldDutySites.InUse(db, company), cancellationToken).ConfigureAwait(false) });
    }

    /// <summary>
    /// The assignment an approved request makes (R-3786): its days, its place, its purpose, and the approver as the person who allowed it, never the person themselves (the workflow asks nobody about their
    /// own request, FR-XM-32). The unique key of the request keeps it to one.
    /// </summary>
    internal static FieldDutyAssignment FromRequest(DutyRequest request, Guid site, DateOnly first, DateOnly last, Guid approver, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        CompanyId = request.CompanyId,
        EmploymentId = request.EmploymentId,
        ValidFrom = first,
        ValidTo = last.AddDays(1),
        SiteIds = JsonSerializer.SerializeToDocument(new[] { site }, JsonSerializerOptions.Web),
        DutyRequestId = request.Id,
        Note = request.Purpose,
        ApprovedBy = approver,
        ApprovedAt = now,
        Status = "active",
        CreatedAt = now,
        CreatedBy = approver,
        UpdatedAt = now,
        UpdatedBy = approver,
    };

    public async Task<PeopleResult> CreateAsync(FieldDutyWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(TaskPermissions.FieldDutyManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (write.EmploymentId is not { } employmentId || write.ValidFrom is not { } from || (write.ValidTo is { } to && to <= from) || write.Note is { Length: > 2000 })
        {
            return PeopleResult.Invalid(Invalid);
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId && Current.Contains(e.Status), cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return PeopleResult.Invalid(Invalid);
        }

        if (await OwnEmployment.IsAsync(db, employment, actor.UserId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(Own); // FR-XM-32: nobody gives themselves a field-duty allowance
        }

        var probe = new FieldDutyAssignment { CompanyId = employment.CompanyId, EmploymentId = employmentId };
        if (!await scope.AllowsAsync(probe, FieldDutyAssignmentAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var sites = (write.SiteIds ?? []).Distinct().ToList();
        if (sites.Count > 50 || (sites.Count > 0 && await db.Set<AttendanceSite>().CountAsync(s => sites.Contains(s.Id) && s.CompanyId == employment.CompanyId && s.Status != "archived", cancellationToken).ConfigureAwait(false) != sites.Count))
        {
            return PeopleResult.Invalid(SitesInvalid);
        }

        GeoPoint? point = null;
        if (write.Area is { } area)
        {
            if (area.SiteId is not null || area.Latitude is not { } lat || area.Longitude is not { } lon || lat is < -90m or > 90m || lon is < -180m or > 180m || area.RadiusM is not { } r || r is <= 0m or > 100_000m)
            {
                return PeopleResult.Invalid(Invalid);
            }

            point = new GeoPoint(lat, lon);
        }

        if (sites.Count == 0 && point is null)
        {
            return PeopleResult.Invalid(SitesInvalid);
        }

        if (write.TaskId is { } taskId && !await db.Set<WorkTask>().AnyAsync(t => t.Id == taskId && t.CompanyId == employment.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Invalid(Invalid);
        }

        var now = clock.UtcNow;
        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        var row = new FieldDutyAssignment
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = employment.CompanyId,
            EmploymentId = employmentId,
            ValidFrom = from,
            ValidTo = write.ValidTo,
            SiteIds = JsonSerializer.SerializeToDocument(sites, JsonSerializerOptions.Web),
            AreaPoint = point is null ? null : TaskPlaceCodec.Seal(point, enc, TaskNames.FieldDutyAreaPurpose),
            AreaRadiusM = point is null ? null : Math.Round(write.Area!.RadiusM!.Value, 2),
            TaskId = write.TaskId,
            Note = string.IsNullOrWhiteSpace(write.Note) ? null : write.Note.Trim(),
            ApprovedBy = actor.UserId,
            ApprovedAt = now,
            Status = "active",
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
        };
        db.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: Body(row));
    }

    public async Task<PeopleResult> CancelAsync(Guid id, FieldDutyCancel cancel, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cancel);
        if (!await permissions.HasPermissionAsync(TaskPermissions.FieldDutyManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<FieldDutyAssignment>().FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, FieldDutyAssignmentAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if ((await OwnEmployment.IdsAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false)).Contains(row.EmploymentId))
        {
            return PeopleResult.Forbidden(Own);
        }

        if (row.Status != "active")
        {
            return PeopleResult.Conflict(NotActive);
        }

        if (string.IsNullOrWhiteSpace(cancel.Reason) || cancel.Reason.Length > 2000)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [TaskStateMachine.ReasonRequired] });
        }

        if (cancel.RowVersion is { } v && v != row.RowVersion)
        {
            return PeopleResult.Conflict(TaskService.Stale);
        }

        var now = clock.UtcNow;
        row.Status = "cancelled";
        row.CancelledAt = now;
        row.CancelledBy = actor.UserId;
        row.CancelReason = cancel.Reason.Trim();
        EmploymentApplier.Bump(row, now, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: Body(row));
    }

    private static object Body(FieldDutyAssignment r) => new
    {
        id = r.Id,
        companyId = r.CompanyId,
        employmentId = r.EmploymentId,
        validFrom = r.ValidFrom,
        validTo = r.ValidTo,
        siteIds = r.SiteIds.RootElement,
        hasArea = r.AreaPoint is not null,
        areaRadiusM = r.AreaRadiusM,
        taskId = r.TaskId,
        dutyRequestId = r.DutyRequestId,
        note = r.Note,
        approvedBy = r.ApprovedBy,
        approvedAt = r.ApprovedAt,
        status = r.Status,
        cancelReason = r.CancelReason,
        rowVersion = r.RowVersion,
    };
}

/// <summary>One site as a form offers it.</summary>
internal sealed record SiteName(Guid Id, string Code, IReadOnlyDictionary<string, string> Name)
{
    /// <summary>Code and English name in one line, for a request's own fields (they are kept as text).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Label => $"{Code} {Name.GetValueOrDefault("en") ?? Name.Values.FirstOrDefault()}".Trim();
}

/// <summary>Names of attendance sites for forms and lists (G25): id, code and name of the place, never a boundary or a position. The caller's right is asked by whoever reads them.</summary>
internal static class FieldDutySites
{
    /// <summary>The sites of a company a field duty may name today: active, no temporary one past its end (<see cref="SiteRules"/> judges the day itself).</summary>
    public static IQueryable<AttendanceSite> InUse(HrmDbContext db, Guid company) => db.Set<AttendanceSite>().Where(s => s.CompanyId == company && s.Status == "active");

    public static async Task<IReadOnlyList<SiteName>> OfAsync(HrmDbContext db, IOrgStructure org, IQueryable<AttendanceSite> sites, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var rows = await sites.AsNoTracking().Select(s => new { s.Id, s.LocationId }).ToListAsync(ct).ConfigureAwait(false);
        var names = (await org.FindAsync(OrgRecordKind.Location, [.. rows.Select(r => r.LocationId).Distinct()], ct).ConfigureAwait(false)).ToDictionary(r => r.Id);
        return [.. rows.Where(r => names.ContainsKey(r.LocationId)).OrderBy(r => names[r.LocationId].Code, StringComparer.Ordinal)
            .Select(r => new SiteName(r.Id, names[r.LocationId].Code, names[r.LocationId].Name))];
    }
}

/// <summary>
/// The mode D contract of S1.64 (<see cref="IFieldDutyAssignments"/>; FR-HRM-ATT-39, slice S1.67a finding 7, R-1006), replacing "none": a position at an instant is within
/// a field duty of the employment when it lies inside an attendance site or area of an active field-duty assignment covering that day, or inside the assigned location of
/// an open task of a field-duty type that runs that day. Judged strictly; how exact the position is, the capture asks with
/// the policy's own threshold. Reads under no permission of the caller and answers only where the position lies seen from these places.
/// </summary>
internal sealed class FieldDutyAssignments(HrmDbContext db, IGeoService geo, IFieldEncryptorProvider keys, EmploymentApplier applier) : IFieldDutyAssignments
{
    private static readonly string[] Working = [TaskStatuses.Assigned, TaskStatuses.Acknowledged, TaskStatuses.InProgress, TaskStatuses.OnHold, TaskStatuses.Returned, TaskStatuses.Submitted];

    public async Task<FieldDutyPlace> PlaceAsync(Guid employmentId, DateTimeOffset at, GeoPoint? position, CancellationToken cancellationToken)
    {
        if (position is null)
        {
            return FieldDutyPlace.None;
        }

        var company = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == employmentId).Select(e => (Guid?)e.CompanyId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (company is not { } companyId)
        {
            return FieldDutyPlace.None;
        }

        var day = await applier.TodayAsync(companyId, at, cancellationToken).ConfigureAwait(false);
        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        var duties = await db.Set<FieldDutyAssignment>().AsNoTracking()
            .Where(d => d.EmploymentId == employmentId && d.Status == "active" && d.ValidFrom <= day && (d.ValidTo == null || d.ValidTo > day)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var any = false;
        foreach (var duty in duties)
        {
            any |= duty.AreaPoint is not null;
            if (duty.AreaPoint is { } sealedPoint && duty.AreaRadiusM is { } radius
                && Inside(GeoShape.Circle(TaskPlaceCodec.Open(sealedPoint, enc, TaskNames.FieldDutyAreaPurpose), radius), position))
            {
                return FieldDutyPlace.There;
            }

            foreach (var site in duty.SiteIds.Deserialize<List<Guid>>() ?? [])
            {
                var fences = await TaskPlaces.FencesAsync(db, keys, site, day, at, cancellationToken).ConfigureAwait(false);
                any |= fences.Count > 0;
                if (fences.Any(f => Inside(f.Shape, position)))
                {
                    return FieldDutyPlace.There;
                }
            }
        }

        // R-1006, FR-XM-32, review S1.67a M4: a task the person made or assigned themselves never covers their own punches.
        var user = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == employmentId).Select(e => e.UserRef).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var zone = await applier.ZoneAsync(companyId, cancellationToken).ConfigureAwait(false);
        var tasks = await db.Set<WorkTask>().AsNoTracking()
            .Where(t => Working.Contains(t.Status) && db.Set<TaskType>().Any(x => x.Id == t.TypeId && x.FieldDuty)
                && (user == null || (t.AssignerUserId != user && t.CreatedBy != user))
                && db.Set<TaskAssignee>().Any(a => a.TaskId == t.Id && a.Active && a.EmploymentId == employmentId)
                && (t.AssignedPoint != null || t.AssignedSiteId != null))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var task in tasks)
        {
            var first = task.StartDate ?? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(task.CreatedAt, zone).DateTime);
            var last = task.DueAt is { } due ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(due, zone).DateTime) : day;
            if (day < first || day > last)
            {
                continue;
            }

            any = true;
            if (task.AssignedPoint is { } point && task.AssignedRadiusM is { } r
                && Inside(GeoShape.Circle(TaskPlaceCodec.Open(point, enc, TaskNames.AssignedPointPurpose), r), position))
            {
                return FieldDutyPlace.There;
            }

            if (task.AssignedSiteId is { } siteId && (await TaskPlaces.FencesAsync(db, keys, siteId, day, at, cancellationToken).ConfigureAwait(false)).Any(f => Inside(f.Shape, position)))
            {
                return FieldDutyPlace.There;
            }
        }

        return any ? FieldDutyPlace.Elsewhere : FieldDutyPlace.None;
    }

    private bool Inside(GeoShape shape, GeoPoint position) => geo.Judge(shape, position, 0m, 0m, null).Result == GeoResults.Inside;
}
