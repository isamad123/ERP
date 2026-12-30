using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Attendance.Location;

/// <summary>
/// The employee's own location record and exceptions, the answer to a returned review, and HR's advisory indicators (slice S1.64b Build items 10 to 12; FR-HRM-ATT-56,
/// -62, -63, -79; R-885, R-887).
/// <list type="bullet">
/// <item>An employee sees only their own phone punches, with the verdict and their own position when one was kept (ATT-79); every answer that shows a position is written
/// to the access log.</item>
/// <item>A returned review is answered by its employee with a new reason (files through <c>/api/doc/attachments</c>, owner type <c>hrm.attendance_exceptions</c>) and goes
/// back to the start of its route (the workflow's resubmission: only the requester may).</item>
/// <item>Indicators list people and sites with at least <c>hrm.att.repeat_exception_threshold</c> location exceptions in the last <c>hrm.att.repeat_exception_days</c>
/// days, within the caller's data scope; advice only (no pay or disciplinary step follows, AIA-05); nothing while either setting is 0.</item>
/// </list>
/// </summary>
internal sealed class LocationExceptionService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    ICallerAccess caller,
    IDataScopeFilter scope,
    IFieldEncryptorProvider keys,
    ISensitiveAccessLog accessLog,
    EmploymentApplier applier,
    AttendanceSettingReader settings,
    IWorkflowService workflow,
    IApproverDirectory approvers,
    IServiceProvider services) : ILocationExceptionService
{
    public const string RangeTooLong = "errors.hrm.location.range_too_long";
    public const string NotReturned = "errors.hrm.location.exception_not_returned";
    public const string ReasonRequired = "errors.hrm.location.reason_required";
    public const string CompanyRequired = "errors.hrm.location.company_required";
    public const string DecisionInvalid = "errors.hrm.location.decision_invalid";
    public const string OwnPunch = "errors.hrm.location.own_exception";
    public const string ReviewRunning = "errors.hrm.location.review_running";
    public const int MaxDays = 93;
    public const int MaxIndicatorRows = 200;

    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice", "separated"];

    public async Task<PeopleResult> MyLocationsAsync(OwnLocationQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var own = await OwnAsync(query.CompanyId, cancellationToken).ConfigureAwait(false);
        if (own.Failure is not null)
        {
            return own.Failure;
        }

        var e = own.Row!;
        var today = await applier.TodayAsync(e.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var to = query.To ?? today;
        var from = query.From ?? to.AddDays(-30);
        if (from > to || to.DayNumber - from.DayNumber >= MaxDays)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["from"] = [RangeTooLong] });
        }

        var events = await db.Set<AttendanceEvent>().AsNoTracking()
            .Where(x => x.EmploymentId == e.Id && x.Source == AttendanceSources.Mobile && x.EventDate >= from && x.EventDate <= to)
            .OrderByDescending(x => x.EventAt).ThenByDescending(x => x.Id)
            .Select(x => new { x.Id, x.EventDate, x.EventAt, x.ReceivedAt, x.Direction, x.IsDuplicate, x.LocationResult, x.DistanceBand, x.IsException })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = events.Select(x => x.Id).ToList();
        var evidence = await db.Set<LocationEvidence>().AsNoTracking().Where(v => v.EmploymentId == e.Id && v.EventDate >= from && v.EventDate <= to && ids.Contains(v.EventId))
            .ToDictionaryAsync(v => v.EventId, cancellationToken).ConfigureAwait(false);
        var exceptions = await db.Set<AttendanceException>().AsNoTracking().Where(x => x.EmploymentId == e.Id && x.EventId != null && ids.Contains(x.EventId.Value))
            .ToDictionaryAsync(x => x.EventId!.Value, cancellationToken).ConfigureAwait(false);
        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        var shown = 0;
        var rows = events.Select(x =>
        {
            var v = evidence.GetValueOrDefault(x.Id);
            object? position = null;
            if (v?.Position is { } sealedPosition)
            {
                var p = LocationEvidenceCodec.Open(sealedPosition, enc);
                position = new { latitude = p.Latitude, longitude = p.Longitude, accuracyM = v.AccuracyM };
                shown++;
            }

            var ex = exceptions.GetValueOrDefault(x.Id);
            return new
            {
                eventId = x.Id,
                workDate = x.EventDate,
                capturedAt = x.EventAt,
                receivedAt = x.ReceivedAt,
                syncedLater = v?.NetworkStatus == "offline", // ATT-68 / OFF-08: shown as synchronised later
                direction = x.Direction,
                duplicate = x.IsDuplicate,
                result = x.LocationResult,
                atFieldDuty = v?.AtFieldDuty == true,
                distanceBand = x.DistanceBand,
                distanceM = v?.DistanceM,
                siteId = v?.SiteId,
                mode = v?.Mode,
                position,
                exception = ex is null ? null : new { id = ex.Id, kind = ex.Kind, status = ex.Status, severity = ex.Severity, review = ex.Route, decidedAt = ex.DecidedAt },
            };
        }).ToList();
        if (shown > 0)
        {
            await accessLog.RecordAsync("hrm.location_evidence", null, ["position"], "view", shown, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { employmentId = e.Id, from, to, items = rows });
    }

    public async Task<PeopleResult> MyExceptionsAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        var own = await OwnAsync(companyId, cancellationToken).ConfigureAwait(false);
        if (own.Failure is not null)
        {
            return own.Failure;
        }

        var e = own.Row!;
        var rows = await db.Set<AttendanceException>().AsNoTracking().Where(x => x.EmploymentId == e.Id && x.EventId != null)
            .OrderByDescending(x => x.CreatedAt).Take(200)
            .Select(x => new
            {
                id = x.Id,
                workDate = x.WorkDate,
                eventId = x.EventId,
                kind = x.Kind,
                status = x.Status,
                severity = x.Severity,
                review = x.Route,
                distanceM = x.DistanceM,
                reason = x.Reason,
                instanceId = x.WorkflowInstanceId,
                decidedAt = x.DecidedAt,
                rowVersion = x.RowVersion,
            }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var instances = rows.Where(r => r.instanceId != null).Select(r => r.instanceId!.Value).ToList();
        var states = await WorkflowStatesAsync(instances, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = e.Id,
            items = rows.Select(r => new
            {
                r.id, r.workDate, r.eventId, r.kind, r.status, r.severity, r.review, r.distanceM, r.reason, r.instanceId, r.decidedAt, r.rowVersion,
                reviewStatus = r.instanceId is { } i ? states.GetValueOrDefault(i) : null,
            }),
        });
    }

    public async Task<PeopleResult> ResubmitAsync(Guid exceptionId, LocationExceptionResubmit resubmit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resubmit);
        if (!await permissions.HasPermissionAsync(AttendancePermissions.Punch, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<AttendanceException>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == exceptionId && x.EventId != null, cancellationToken).ConfigureAwait(false);
        var employment = row is null ? null : await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == row.EmploymentId, cancellationToken).ConfigureAwait(false);
        if (row is null || employment is null || employment.UserRef != actor.UserId)
        {
            return PeopleResult.NotFound; // only the person whose punch it is answers a returned review
        }

        if (string.IsNullOrWhiteSpace(resubmit.Reason) || resubmit.Reason.Length > LocationCaptureService.MaxReason)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [ReasonRequired] });
        }

        if (row.Status != "open" || row.WorkflowInstanceId is not { } instance || (await WorkflowStatesAsync([instance], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(instance) != "returned")
        {
            return PeopleResult.Conflict(NotReturned);
        }

        if (resubmit.RowVersion is { } version && version != row.RowVersion)
        {
            return PeopleResult.Conflict("errors.data.concurrency");
        }

        var now = clock.UtcNow;
        PeopleResult? answer = null;
        try
        {
            var strategy = db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                var tracked = await db.Set<AttendanceException>().FirstAsync(x => x.Id == exceptionId, cancellationToken).ConfigureAwait(false);
                tracked.Reason = resubmit.Reason.Trim();
                tracked.RowVersion++;
                tracked.UpdatedAt = now;
                tracked.UpdatedBy = actor.UserId;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                var reviewer = await LocationExceptionReview.ReviewerAsync(approvers, employment.Id, tracked.Route!, tracked.WorkDate, cancellationToken).ConfigureAwait(false);
                await workflow.ResubmitAsync(LocationNames.ExceptionDocumentType, tracked.Id, LocationExceptionReview.Values(tracked, employment, tracked.Route!, reviewer),
                    db.Database.CurrentTransaction!.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                answer = new PeopleResult(PeopleOutcome.Pending, Body: new { id = tracked.Id, status = tracked.Status, reviewStatus = "running", rowVersion = tracked.RowVersion });
            }).ConfigureAwait(false);
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey);
        }

        return answer!;
    }

    public async Task<PeopleResult> DecideAsync(Guid exceptionId, LocationExceptionDecide decide, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(decide);
        if (!await permissions.HasPermissionAsync(LocationPermissions.ExceptionsDecide, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<AttendanceException>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == exceptionId && x.EventId != null, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, AttendanceExceptionAccess.Scope, "decide", new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (decide.Decision is not ("accept" or "reject"))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["decision"] = [DecisionInvalid] });
        }

        var employee = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == row.EmploymentId).Select(e => e.UserRef).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (employee == actor.UserId)
        {
            return PeopleResult.Forbidden(OwnPunch); // FR-XM-32: nobody decides their own exception
        }

        if (row.Status != "open")
        {
            return PeopleResult.Conflict(LocationExceptionDecision.NotOpen);
        }

        // Review S1.64b M1: only an exception whose review does not run is decided here; a running review is decided in its task (the route's reviewer).
        if (row.WorkflowInstanceId is { } instance && (await WorkflowStatesAsync([instance], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(instance) == "running")
        {
            return PeopleResult.Conflict(ReviewRunning);
        }

        if (decide.RowVersion is { } version && version != row.RowVersion)
        {
            return PeopleResult.Conflict("errors.data.concurrency");
        }

        var now = clock.UtcNow;
        string? refusal = null;
        AttendanceException? decided = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var tracked = await db.Set<AttendanceException>().FromSql($"select * from hrm.attendance_exceptions where id = {exceptionId} for update").FirstAsync(cancellationToken).ConfigureAwait(false);
            if (tracked.RowVersion != row.RowVersion)
            {
                refusal = "errors.data.concurrency";
                return;
            }

            refusal = await LocationExceptionDecision.ApplyAsync(services, db, tracked, decide.Decision == "accept", db.Database.CurrentTransaction!.GetDbTransaction(), now, actor.UserId,
                cancellationToken).ConfigureAwait(false);
            if (refusal is null)
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                decided = tracked;
            }
        }).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        return refusal is not null
            ? PeopleResult.Conflict(refusal)
            : new PeopleResult(PeopleOutcome.Done, Body: new { id = decided!.Id, status = decided.Status, decidedAt = decided.DecidedAt, rowVersion = decided.RowVersion });
    }

    public async Task<PeopleResult> IndicatorsAsync(LocationIndicatorQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.CompanyId is not { } company)
        {
            return PeopleResult.Invalid(CompanyRequired);
        }

        if (!await permissions.HasPermissionAsync(LocationPermissions.IndicatorsRead, cancellationToken).ConfigureAwait(false)
            || !await caller.CoversCompanyAsync(LocationPermissions.IndicatorsRead, company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var threshold = await settings.IntAsync(HrmSettingKeys.HrmAttRepeatExceptionThreshold, company, 0, cancellationToken).ConfigureAwait(false);
        var days = await settings.IntAsync(HrmSettingKeys.HrmAttRepeatExceptionDays, company, 0, cancellationToken).ConfigureAwait(false);
        if (threshold <= 0 || days <= 0)
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new { companyId = company, configured = false, people = Array.Empty<object>(), sites = Array.Empty<object>() });
        }

        var today = await applier.TodayAsync(company, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var since = today.AddDays(-(days - 1));
        var counted = await (from x in db.Set<AttendanceException>().AsNoTracking()
                             where x.CompanyId == company && x.EventId != null && x.EventDate >= since
                             join v in db.Set<LocationEvidence>().AsNoTracking() on new { Id = x.EventId!.Value, Date = x.EventDate!.Value } equals new { Id = v.EventId, Date = v.EventDate } into ev
                             from v in ev.DefaultIfEmpty()
                             select new { x.Id, x.EmploymentId, x.Kind, SiteId = v == null ? null : v.SiteId }).ToListAsync(cancellationToken).ConfigureAwait(false);

        // Only people the caller's data scope on attendance exceptions covers are counted (a site's count is of those people too).
        var source = new DbContextScopeSource(db);
        var visible = new HashSet<Guid>();
        foreach (var employmentId in counted.Select(c => c.EmploymentId).Distinct())
        {
            if (await scope.AllowsAsync(new AttendanceException { CompanyId = company, EmploymentId = employmentId }, AttendanceExceptionAccess.Scope, "read", source, cancellationToken).ConfigureAwait(false))
            {
                visible.Add(employmentId);
            }
        }

        var mine = counted.Where(c => visible.Contains(c.EmploymentId)).ToList();
        var numbers = await db.Set<Employment>().AsNoTracking().Where(x => visible.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.EmployeeNo, cancellationToken).ConfigureAwait(false);
        var people = mine.GroupBy(c => c.EmploymentId).Where(g => g.Count() >= threshold).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Take(MaxIndicatorRows)
            .Select(g => new { employmentId = g.Key, employeeNo = numbers.GetValueOrDefault(g.Key), count = g.Count(), kinds = g.GroupBy(c => c.Kind).ToDictionary(k => k.Key, k => k.Count()) }).ToList();
        var sites = mine.Where(c => c.SiteId != null).GroupBy(c => c.SiteId!.Value).Where(g => g.Count() >= threshold).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Take(MaxIndicatorRows)
            .Select(g => new { siteId = g.Key, count = g.Count(), people = g.Select(c => c.EmploymentId).Distinct().Count() }).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            companyId = company,
            configured = true,
            since,
            threshold,
            advisory = "hrm.location.indicators.advisory", // advice only: no pay or disciplinary step follows (FR-HRM-ATT-62, AIA-05)
            people,
            sites,
        });
    }

    private async Task<Dictionary<Guid, string>> WorkflowStatesAsync(List<Guid> instances, CancellationToken ct)
    {
        if (instances.Count == 0)
        {
            return [];
        }

        var ids = instances.ToArray();
        return await db.Database.SqlQuery<WorkflowState>($"select id as \"Id\", status as \"Status\" from wf.workflow_instances where id = any({ids})")
            .ToDictionaryAsync(s => s.Id, s => s.Status, ct).ConfigureAwait(false);
    }

    private async Task<(Employment? Row, PeopleResult? Failure)> OwnAsync(Guid? companyId, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(AttendancePermissions.Punch, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        var query = db.Set<Employment>().AsNoTracking().Where(x => x.UserRef == actor.UserId && CurrentStatuses.Contains(x.Status));
        if (companyId is { } wanted)
        {
            query = query.Where(x => x.CompanyId == wanted);
        }

        var found = await query.OrderBy(x => x.EmployeeNo).Take(2).ToListAsync(ct).ConfigureAwait(false);
        return found.Count switch
        {
            0 => (null, PeopleResult.Invalid(AttendanceCaptureService.NoEmployment)),
            1 => (found[0], null),
            _ => (null, PeopleResult.Invalid(AttendanceCaptureService.CompanyRequired)),
        };
    }

    private sealed record WorkflowState(Guid Id, string Status);
}
