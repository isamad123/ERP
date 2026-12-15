using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Tasks;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Attendance;
using Erp.Hrm.Infrastructure.Attendance.Location;
using Erp.Hrm.Infrastructure.Attendance.Sites;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Contracts.Geo;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Sync;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Tasks;

/// <summary>A task event's location as judged: nothing to keep (not captured, or location switched off), a refusal, or the verdict and what to write.</summary>
internal sealed record TaskLocationJudged(
    PeopleResult? Refusal,
    bool Checked,
    TaskLocationDecision? Decision,
    GeoPoint? Position,
    decimal? AccuracyM,
    string? LocationStatus,
    Guid? SiteId,
    Guid? FenceId,
    CurrentDeviceFacts? Phone,
    bool SentLater,
    bool MockReported,
    bool MockSeen,
    string? Reason)
{
    public static TaskLocationJudged NotChecked { get; } = new(null, false, null, null, null, null, null, null, null, false, false, false, null);

    public static TaskLocationJudged Refused(PeopleResult refusal) => new(refusal, false, null, null, null, null, null, null, null, false, false, false, null);
}

/// <summary>
/// The location of a task event (slice S1.67a Build item 8; FR-HRM-TFA-35, -37 to -44, BR-TFA-C, DAT-03; R-996). Only the events the task's location policy names
/// capture a position (the default is none); with the company switch <c>hrm.att.location_enabled</c> off a task event keeps time only (never bypassed). Otherwise the
/// event must come from the person's registered phone, the S1.64 location notice must be acknowledged (as at capture for an event sent later), and the position is
/// judged with the accuracy rule against the assigned location (an attendance site's boundaries in force that day, or the point and radius) under the task's
/// out-of-area rule. The evidence is a row of the S1.64 table <c>hrm.location_evidence</c> (subject <c>task_event</c>), the position sealed and kept only while
/// <c>hrm.att.evidence_retention_months</c> is set. No position, boundary or distance is written to a log.
/// </summary>
internal sealed class TaskLocationCapture(
    HrmDbContext db,
    ICurrentActor actor,
    ICurrentClientAction current,
    ICurrentDevice device,
    IGeoService geo,
    IFieldEncryptorProvider keys,
    AttendanceSettingReader settings)
{
    public const string PhoneOnly = "errors.hrm.task.location.phone_only";
    public const string Required = "errors.hrm.task.location.required";

    public async Task<TaskLocationJudged> JudgeAsync(WorkTask task, Guid employmentId, string eventKind, TaskLocationWrite? write, DateOnly eventDate, DateTimeOffset capturedAt, CancellationToken ct)
    {
        var policy = TaskLocationPolicy.Parse(task.LocationPolicy.RootElement).Policy;
        if (!policy.Captures(eventKind))
        {
            return write is { Latitude: not null } or { Longitude: not null }
                ? TaskLocationJudged.Refused(PeopleResult.Invalid(TaskRules.LocationNotCaptured)) // TFA-38: an event that takes no position never stores one
                : TaskLocationJudged.NotChecked;
        }

        if (!await settings.BoolAsync(HrmSettingKeys.HrmAttLocationEnabled, task.CompanyId, ct).ConfigureAwait(false))
        {
            return TaskLocationJudged.NotChecked; // location off means time only (slice Build item 8)
        }

        var phone = await device.FactsAsync(ct).ConfigureAwait(false);
        if (phone is null)
        {
            return TaskLocationJudged.Refused(PeopleResult.Forbidden(PhoneOnly));
        }

        if (write is null)
        {
            return TaskLocationJudged.Refused(PeopleResult.Fields(new Dictionary<string, string[]> { ["location"] = [Required] }));
        }

        if (Check(write) is { } invalid)
        {
            return TaskLocationJudged.Refused(invalid);
        }

        var skew = await settings.IntAsync(KernelSettingKeys.ItgSyncClockSkewFlagSeconds, task.CompanyId, 300, ct).ConfigureAwait(false);
        var sentLater = current.IsPresent && current.ReceivedAt - capturedAt > TimeSpan.FromSeconds(skew);
        var noticeAt = sentLater ? capturedAt : current.IsPresent ? current.ReceivedAt : capturedAt;
        var version = await LocationNoticeStore.VersionAtAsync(db, task.CompanyId, noticeAt, ct).ConfigureAwait(false);
        if (version is null)
        {
            return TaskLocationJudged.Refused(PeopleResult.Conflict(LocationCaptureService.NoticeMissing));
        }

        if (!await LocationNoticeStore.AcknowledgedByAsync(db, employmentId, version.Value, noticeAt, ct).ConfigureAwait(false))
        {
            return TaskLocationJudged.Refused(PeopleResult.Conflict(LocationCaptureService.NoticeNotAcknowledged, new Dictionary<string, object?> { ["versionNo"] = version.Value }));
        }

        GeoPoint? position = write.Status == LocationStatuses.Ok ? new GeoPoint(Math.Round(write.Latitude!.Value, 6), Math.Round(write.Longitude!.Value, 6)) : null;
        var (judgement, siteId, fenceId, hasPlace) = position is null ? (null, null, null, task.AssignedSiteId is not null || task.AssignedPoint is not null)
            : await PlaceAsync(task, position, write.AccuracyM!.Value, policy, eventDate, capturedAt, ct).ConfigureAwait(false);
        var mockSeen = phone.RiskSignals.Contains("mock_location_seen", StringComparer.Ordinal);
        var facts = new TaskLocationFacts(eventKind, write.Status!, judgement, hasPlace, write.MockLocation == true, mockSeen, write.Reason);
        var decision = TaskRules.DecideLocation(policy, facts);
        if (decision.Refused)
        {
            return TaskLocationJudged.Refused(PeopleResult.Invalid(decision.RefusalKey!) with
            {
                Extensions = new Dictionary<string, object?> { ["result"] = decision.Result, ["distanceM"] = decision.DistanceM },
            });
        }

        return new TaskLocationJudged(null, true, decision, position, write.Status == LocationStatuses.Ok ? write.AccuracyM : null, write.Status, siteId, fenceId, phone, sentLater,
            write.MockLocation == true, mockSeen, string.IsNullOrWhiteSpace(write.Reason) ? null : write.Reason.Trim());
    }

    /// <summary>Writes the evidence row of a judged event in the caller's transaction (the event is the task's history row <paramref name="activityId"/>).</summary>
    public async Task WriteAsync(WorkTask task, Guid employmentId, string eventKind, Guid activityId, DateOnly eventDate, DateTimeOffset capturedAt, DateTimeOffset now,
        TaskLocationJudged judged, CancellationToken ct)
    {
        if (!judged.Checked || judged.Decision is null)
        {
            return;
        }

        var retention = await settings.IntAsync(HrmSettingKeys.HrmAttEvidenceRetentionMonths, task.CompanyId, 0, ct).ConfigureAwait(false);
        var grid = await settings.IntAsync(HrmSettingKeys.HrmAttMapGridDecimals, task.CompanyId, 0, ct).ConfigureAwait(false);
        var keep = judged.Position is not null && retention > 0;
        var enc = await keys.GetAsync(ct).ConfigureAwait(false);
        byte[]? sealedPosition = keep ? LocationEvidenceCodec.Seal(judged.Position!, enc) : null;
        DateOnly? until = keep ? LocationCaptureRules.RetentionUntil(eventDate, retention) : null;
        var cell = keep && grid > 0 ? LocationCaptureRules.GridCell(judged.Position!, grid) : null;
        var flags = new JsonObject
        {
            ["mock_reported"] = judged.MockReported,
            ["mock_seen_on_device"] = judged.MockSeen,
            ["clock_skew"] = current.IsPresent && current.ClockFlagged,
            ["late_sync"] = current.IsPresent && current.LateForReview,
            ["flagged"] = judged.Decision.Flagged,
        }.ToJsonString();
        var id = Guid.CreateVersion7(now);
        var phone = judged.Phone!;
        var network = judged.SentLater ? "offline" : "online";
        var deviceTime = current.IsPresent ? current.DeviceTime : null;
        var receivedAt = current.IsPresent ? current.ReceivedAt : now;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            insert into hrm.location_evidence (id, company_id, event_id, event_date, employment_id, captured_at, device_time, received_at, position, accuracy_m, grid_cell,
                location_status, result, mode, policy_version_id, site_id, fence_id, distance_m, device_id, platform, app_version, network_status, risk_flags, reason,
                retention_until, subject_kind, task_id, task_event_kind, created_at, created_by)
            values ({id}, {task.CompanyId}, {activityId}, {eventDate}, {employmentId}, {capturedAt}, {deviceTime}, {receivedAt}, {sealedPosition}, {judged.AccuracyM}, {cell},
                {judged.LocationStatus}, {judged.Decision.Result}, {(string?)null}, {(Guid?)null}, {judged.SiteId}, {judged.FenceId}, {judged.Decision.DistanceM}, {phone.DeviceId},
                {phone.Platform}, {phone.AppVersion}, {network}, {flags}::jsonb, {judged.Reason}, {until}, 'task_event', {task.Id}, {eventKind}, {now}, {actor.UserId})
            """, ct).ConfigureAwait(false);
    }

    private static PeopleResult? Check(TaskLocationWrite write)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (write.Status is null || !LocationStatuses.All.Contains(write.Status, StringComparer.Ordinal))
        {
            errors["location.status"] = [LocationCaptureService.StatusInvalid];
        }
        else if (write.Status == LocationStatuses.Ok)
        {
            if (write.Latitude is not { } lat || write.Longitude is not { } lon || lat is < -90m or > 90m || lon is < -180m or > 180m)
            {
                errors["location.position"] = [LocationCaptureService.PositionInvalid];
            }

            if (write.AccuracyM is not { } accuracy || accuracy < 0m || accuracy > 100_000m)
            {
                errors["location.accuracyM"] = [LocationCaptureService.AccuracyInvalid];
            }
        }
        else if (write.Latitude is not null || write.Longitude is not null)
        {
            errors["location.position"] = [LocationCaptureService.PositionInvalid];
        }

        if (write.Reason is { Length: > LocationCaptureService.MaxReason })
        {
            errors["location.reason"] = [LocationCaptureService.ReasonTooLong];
        }

        return errors.Count == 0 ? null : PeopleResult.Fields(errors);
    }

    /// <summary>The assigned location's verdict: an attendance site's boundaries in force on the day (inside if any is inside, else the nearest), or the point and radius.</summary>
    private async Task<(GeoJudgement? Judgement, Guid? SiteId, Guid? FenceId, bool HasPlace)> PlaceAsync(WorkTask task, GeoPoint position, decimal accuracy, TaskLocationPolicy policy,
        DateOnly day, DateTimeOffset at, CancellationToken ct)
    {
        if (task.AssignedPoint is { } sealedPoint && task.AssignedRadiusM is { } radius)
        {
            var enc = await keys.GetAsync(ct).ConfigureAwait(false);
            var centre = TaskPlaceCodec.Open(sealedPoint, enc, TaskNames.AssignedPointPurpose);
            return (geo.Judge(GeoShape.Circle(centre, radius), position, accuracy, policy.ToleranceM, policy.AccuracyThresholdM), null, null, true);
        }

        if (task.AssignedSiteId is not { } siteId)
        {
            return (null, null, null, false);
        }

        var fences = await TaskPlaces.FencesAsync(db, keys, siteId, day, at, ct).ConfigureAwait(false);
        if (fences.Count == 0)
        {
            return (null, siteId, null, true); // the site validates nothing that day (inactive or expired): judged as unvalidated, never inside
        }

        var judged = fences.Select(f => (f.FenceId, J: geo.Judge(f.Shape, position, accuracy, policy.ToleranceM, policy.AccuracyThresholdM))).ToList();
        var best = judged.FirstOrDefault(j => j.J.Result == GeoResults.Inside);
        if (best == default)
        {
            best = judged.FirstOrDefault(j => j.J.Result == GeoResults.AccuracyInsufficient);
        }

        if (best == default)
        {
            best = judged.OrderBy(j => j.J.BoundaryDistanceM).First();
        }

        return (best.J, siteId, best.FenceId, true);
    }
}

/// <summary>The boundaries of one attendance site in force on a day and instant, decrypted (S1.64a's rules: the site's state, the fence versions in force).</summary>
internal static class TaskPlaces
{
    public static async Task<IReadOnlyList<SiteFence>> FencesAsync(HrmDbContext db, IFieldEncryptorProvider keys, Guid siteId, DateOnly day, DateTimeOffset at, CancellationToken ct)
    {
        var site = await db.Set<AttendanceSite>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == siteId, ct).ConfigureAwait(false);
        if (site is null || !SiteRules.InForce(SiteSupport.State(site), day, at))
        {
            return [];
        }

        var rows = await db.Set<GeoFence>().AsNoTracking().Where(f => f.SiteId == siteId).ToListAsync(ct).ConfigureAwait(false);
        var enc = await keys.GetAsync(ct).ConfigureAwait(false);
        return [.. SiteRules.InForce(rows.Select(SiteSupport.Version), day).Select(v => rows.First(f => f.Id == v.Id))
            .Select(f => new SiteFence(f.Id, f.FenceNo, f.VersionNo, f.ValidFrom, FenceGeometry.Open(f, enc)))];
    }
}
