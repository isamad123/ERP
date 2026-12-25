using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Contracts.Geo;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Attendance.Location;

/// <summary>
/// The capture of a phone punch (slice S1.64b Build items 7 to 10; FR-HRM-ATT-36 to -51, -53 to -57, -65, -82, OFF-04, OFF-08, GHR-13; BR-ATT-B; R-870 to R-879).
/// <list type="number">
/// <item>Only the signed-in person's own employment on a registered phone, sent through the S1.61 receipt filter (<c>Idempotency-Key</c>): the capture time is the
/// receipt's capture time with the phone's clock difference taken out, the receipt time is the server's.</item>
/// <item>With <c>hrm.att.location_enabled</c> off, or no <c>attendance_location</c> policy for the person on the capture date, the punch records time and device only
/// (FR-HRM-ATT-82): no position, no verdict (R-871).</item>
/// <item>Otherwise the current location notice must be acknowledged (ATT-43, R-872); the policy in force on the capture date and the person's sites and boundaries of
/// that day (<see cref="IAttendanceSites"/>) decide through <see cref="LocationCaptureRules"/>; a refusal stores nothing but the receipt.</item>
/// <item>An accepted punch is written with its evidence, its exception and the exception's review in one transaction with the receipt; the position is sealed with the
/// customer's key and kept only while <c>hrm.att.evidence_retention_months</c> is set (R-871).</item>
/// </list>
/// No position, boundary or distance is written to a log; refusals carry only keys and the distance the person's own phone may show.
/// </summary>
internal sealed class LocationCaptureService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    ICurrentClientAction current,
    IClientActions actions,
    ICurrentDevice device,
    IAttendanceEventStore store,
    EmploymentApplier applier,
    IPolicyResolver policies,
    IAttendanceSites sites,
    IGeoService geo,
    IFieldDutyAssignments fieldDuty,
    IFieldEncryptorProvider keys,
    AttendanceSettingReader settings,
    IWorkflowService workflow,
    IApproverDirectory approvers,
    ISettingChanges settingChanges,
    Trails.TrailSessions trails) : IAttendanceLocationCapture
{
    public const string PhoneOnly = "errors.hrm.location.phone_only";
    public const string KeyRequired = "errors.hrm.location.key_required";
    public const string NoticeMissing = "errors.hrm.location.notice_missing";
    public const string NoticeNotAcknowledged = "errors.hrm.location.notice_not_acknowledged";
    public const string Sequence = "errors.hrm.location.sequence";
    public const string StatusInvalid = "errors.hrm.location.status_invalid";
    public const string PositionInvalid = "errors.hrm.location.position_invalid";
    public const string AccuracyInvalid = "errors.hrm.location.accuracy_invalid";
    public const string ReasonTooLong = "errors.hrm.location.reason_too_long";
    public const int MaxReason = 500;

    private static readonly string[] CurrentStatuses = ["active", "on_notice"];
    private static readonly string[] Directions = [AttendanceDirections.In, AttendanceDirections.Out, AttendanceDirections.BreakOut, AttendanceDirections.BreakIn];

    public async Task<PeopleResult> CaptureAsync(LocationPunch punch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(punch);
        if (!await permissions.HasPermissionAsync(AttendancePermissions.Punch, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var phone = await device.FactsAsync(cancellationToken).ConfigureAwait(false);
        if (phone is null)
        {
            return PeopleResult.Forbidden(PhoneOnly);
        }

        if (!current.IsPresent || string.IsNullOrEmpty(current.Key))
        {
            return PeopleResult.Invalid(KeyRequired);
        }

        if (Check(punch) is { } invalid)
        {
            return invalid;
        }

        var employment = await OwnEmploymentAsync(punch.CompanyId, cancellationToken).ConfigureAwait(false);
        if (employment.Failure is not null)
        {
            return employment.Failure;
        }

        var e = employment.Row!;
        var capturedAt = current.EffectiveCaptureAt;
        var eventDate = await applier.TodayAsync(e.CompanyId, capturedAt, cancellationToken).ConfigureAwait(false);
        // Review S1.64b M3 (R-874 as amended): the server decides whether the punch was sent later, never the phone alone. The capture time with the phone's clock difference
        // taken out is accurate to the kernel's clock-difference threshold, so a receipt later than that means the phone held the punch (offline for the policy).
        var skew = await settings.IntAsync(KernelSettingKeys.ItgSyncClockSkewFlagSeconds, e.CompanyId, 300, cancellationToken).ConfigureAwait(false);
        var sentLater = punch.Offline == true || current.ReceivedAt - capturedAt > TimeSpan.FromSeconds(skew);
        var mode = await PolicyAsync(e, eventDate, capturedAt, sentLater && punch.Latitude is null && punch.Longitude is null, cancellationToken).ConfigureAwait(false);
        Judged? judged = null;
        if (mode is { } policy)
        {
            // Review S1.64b M2 (R-872 as amended): the notice is judged as at the capture of a punch sent later (the version the person had accepted then), else as now.
            if (await NoticeRefusalAsync(e, sentLater ? capturedAt : current.ReceivedAt, cancellationToken).ConfigureAwait(false) is { } noNotice)
            {
                return noNotice;
            }

            judged = await JudgeAsync(e, policy.Parsed, punch, phone, eventDate, capturedAt, sentLater, cancellationToken).ConfigureAwait(false);
            if (judged.Decision.Outcome == CaptureOutcome.Rejected)
            {
                return await RefuseAsync(judged.Decision, policy.Parsed.Mode, cancellationToken).ConfigureAwait(false);
            }
        }

        if (await settings.TextAsync(HrmSettingKeys.HrmAttMobileSequenceRule, e.CompanyId, cancellationToken).ConfigureAwait(false) == "refuse"
            && punch.Direction is AttendanceDirections.In or AttendanceDirections.Out
            && !LocationCaptureRules.SequenceAllowed(punch.Direction, await LastInOrOutAsync(e.Id, eventDate, capturedAt, cancellationToken).ConfigureAwait(false)))
        {
            return PeopleResult.Invalid(Sequence);
        }

        return await WriteAsync(e, punch, phone, mode, judged, eventDate, capturedAt, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A refusal by the rules (BR-ATT-B; ATT-36: the regularization path stays open): nothing is stored but the receipt, recorded here so the answer keeps the verdict and
    /// the distance the phone shows; the receipt's reference carries the distance for a retry that lost the first answer (<c>distance_m=…</c>). Never a position.
    /// </summary>
    private async Task<PeopleResult> RefuseAsync(CaptureDecision decision, string mode, CancellationToken ct)
    {
        var reference = decision.DistanceM is { } d ? "distance_m=" + d.ToString("0.##", CultureInfo.InvariantCulture) : null;
        ClientActionReceipt? receipt = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            receipt = await actions.RecordAsync(tx.GetDbTransaction(), new ClientActionResult(ClientActionOutcome.Rejected, 400, reference, decision.RefusalKey), ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
        return PeopleResult.Invalid(decision.RefusalKey!) with
        {
            Extensions = new Dictionary<string, object?>
            {
                ["result"] = decision.Result,
                ["distanceM"] = decision.DistanceM,
                ["mode"] = mode,
                ["receipt"] = receipt,
            },
        };
    }

    private static PeopleResult? Check(LocationPunch punch)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (punch.Direction is null || !Directions.Contains(punch.Direction, StringComparer.Ordinal))
        {
            errors["direction"] = [AttendanceCaptureService.DirectionRequired];
        }

        if (punch.LocationStatus is null || !LocationStatuses.All.Contains(punch.LocationStatus, StringComparer.Ordinal))
        {
            errors["locationStatus"] = [StatusInvalid];
        }
        else if (punch.LocationStatus == LocationStatuses.Ok)
        {
            if (punch.Latitude is not { } lat || punch.Longitude is not { } lon || lat is < -90m or > 90m || lon is < -180m or > 180m)
            {
                errors["position"] = [PositionInvalid];
            }

            if (punch.AccuracyM is not { } accuracy || accuracy < 0m || accuracy > 100_000m)
            {
                errors["accuracyM"] = [AccuracyInvalid];
            }
        }
        else if (punch.Latitude is not null || punch.Longitude is not null)
        {
            errors["position"] = [PositionInvalid]; // no position is accepted with a status saying there is none
        }

        if (punch.Reason is { Length: > MaxReason })
        {
            errors["reason"] = [ReasonTooLong];
        }

        return errors.Count == 0 ? null : PeopleResult.Fields(errors);
    }

    private async Task<(Employment? Row, PeopleResult? Failure)> OwnEmploymentAsync(Guid? companyId, CancellationToken ct)
    {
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

    /// <summary>
    /// The policy of the capture date, or null when location is switched off for the company or no policy applies (time and device only, R-871). Review S1.64b L5 and S1.64c
    /// M1 (R-981, R-989): a punch the phone held while it was told location was off (sent later and with no position) is judged by the switch's value at its capture; when
    /// that value was off it records time and device only. A punch with a position, or one sent at once, is always judged by today's switch and policy.
    /// </summary>
    private async Task<AppliedPolicy?> PolicyAsync(Employment e, DateOnly day, DateTimeOffset capturedAt, bool heldWithoutPosition, CancellationToken ct)
    {
        if (!await settings.BoolAsync(HrmSettingKeys.HrmAttLocationEnabled, e.CompanyId, ct).ConfigureAwait(false))
        {
            return null;
        }

        if (heldWithoutPosition && await settingChanges.ValueAtAsync(HrmSettingKeys.HrmAttLocationEnabled, e.CompanyId, capturedAt, ct).ConfigureAwait(false) is { ValueKind: JsonValueKind.False })
        {
            return null;
        }

        var resolution = await policies.ResolveAsync(e.Id, AttendanceLocationPolicy.PolicyType, day, ct).ConfigureAwait(false);
        return resolution?.Policy is { } match ? new AppliedPolicy(match.VersionId, AttendanceLocationPolicy.Parse(match.Parameters)) : null;
    }

    private async Task<PeopleResult?> NoticeRefusalAsync(Employment e, DateTimeOffset at, CancellationToken ct)
    {
        var version = await LocationNoticeStore.VersionAtAsync(db, e.CompanyId, at, ct).ConfigureAwait(false);
        if (version is null)
        {
            return PeopleResult.Conflict(NoticeMissing);
        }

        return await LocationNoticeStore.AcknowledgedByAsync(db, e.Id, version.Value, at, ct).ConfigureAwait(false)
            ? null
            : PeopleResult.Conflict(NoticeNotAcknowledged, new Dictionary<string, object?> { ["versionNo"] = version.Value });
    }

    private async Task<Judged> JudgeAsync(Employment e, AttendanceLocationPolicy policy, LocationPunch punch, CurrentDeviceFacts phone, DateOnly day, DateTimeOffset at, bool sentLater, CancellationToken ct)
    {
        GeoPoint? position = punch.LocationStatus == LocationStatuses.Ok ? new GeoPoint(Math.Round(punch.Latitude!.Value, 6), Math.Round(punch.Longitude!.Value, 6)) : null;
        var mine = await sites.SitesOfAsync(e.Id, day, at, ct).ConfigureAwait(false);
        var judgements = new List<FenceJudgement>();
        if (position is not null && mine is not null)
        {
            foreach (var site in mine.Sites.Where(s => s.ExpiresAt is null || at < s.ExpiresAt))
            {
                judgements.AddRange(site.Fences.Select(f => new FenceJudgement(site.SiteId, f.FenceId,
                    geo.Judge(f.Shape, position, punch.AccuracyM!.Value, policy.ToleranceM, policy.AccuracyThresholdM))));
            }
        }

        var inAssignment = policy.Mode == AttendanceLocationPolicy.ModeFieldDuty && await fieldDuty.CoversAsync(e.Id, at, position, ct).ConfigureAwait(false);
        var facts = new CaptureFacts(punch.Direction!, punch.LocationStatus!, judgements, mine is { Sites.Count: > 0 }, inAssignment, punch.MockLocation == true,
            phone.RiskSignals.Contains("mock_location_seen", StringComparer.Ordinal), current.ClockFlagged, current.LateForReview, sentLater, punch.Reason);
        return new Judged(LocationCaptureRules.Decide(policy, facts), position, facts);
    }

    private async Task<string?> LastInOrOutAsync(Guid employmentId, DateOnly day, DateTimeOffset before, CancellationToken ct) =>
        await db.Set<AttendanceEvent>().AsNoTracking()
            .Where(x => x.EmploymentId == employmentId && x.EventDate == day && !x.IsDuplicate && x.EventAt <= before
                        && (x.Direction == AttendanceDirections.In || x.Direction == AttendanceDirections.Out)
                        && !db.Set<AttendanceEvent>().Any(s => s.SupersedesEventId == x.Id)
                        // review S1.64b L2 (R-883): a punch that does not count (its exception rejected, or held and not accepted) does not set the order either
                        && !db.Set<AttendanceException>().Any(r => r.EventId == x.Id
                            && (r.Status == "rejected" || (LocationExceptionKinds.Holding.Contains(r.Kind) && r.Status != "accepted"))))
            .OrderByDescending(x => x.EventAt).ThenByDescending(x => x.Id).Select(x => x.Direction).FirstOrDefaultAsync(ct).ConfigureAwait(false);

    private async Task<PeopleResult> WriteAsync(Employment e, LocationPunch punch, CurrentDeviceFacts phone, AppliedPolicy? applied, Judged? judged, DateOnly eventDate,
        DateTimeOffset capturedAt, CancellationToken ct)
    {
        var decision = judged?.Decision;
        var kind = decision?.ExceptionKind;
        var retention = applied is null ? 0 : await settings.IntAsync(HrmSettingKeys.HrmAttEvidenceRetentionMonths, e.CompanyId, 0, ct).ConfigureAwait(false);
        var grid = applied is null ? 0 : await settings.IntAsync(HrmSettingKeys.HrmAttMapGridDecimals, e.CompanyId, 0, ct).ConfigureAwait(false);
        var enc = await keys.GetAsync(ct).ConfigureAwait(false);
        var storedKey = AttendanceRules.StoredKey(AttendanceSources.Mobile, e.Id.ToString("D"), current.Key!);
        var mark = decision is null ? null : new LocationMark(decision.Result, decision.DistanceBand, kind is not null);
        PeopleResult? answer = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var stored = (await store.AppendAsync([new AttendanceEventInput(e.Id, capturedAt, punch.Direction!, AttendanceSources.Mobile, storedKey, Location: mark)], ct)
                .ConfigureAwait(false))[0];
            if (stored.Status == AttendanceEventOutcome.Refused)
            {
                await tx.RollbackAsync(ct).ConfigureAwait(false);
                answer = PeopleResult.Invalid(stored.Error!);
                return;
            }

            var eventId = stored.EventId!.Value;
            var now = clock.UtcNow;
            var duplicate = stored.Status == AttendanceEventOutcome.AlreadyReceived || stored.IsDuplicate;
            if (stored.Status == AttendanceEventOutcome.Stored && decision is not null && judged is not null && applied is not null)
            {
                await EvidenceAsync(e, eventId, eventDate, capturedAt, punch, phone, applied, judged, retention, grid, enc, now, ct).ConfigureAwait(false);
            }

            AttendanceException? exception = null;
            if (!duplicate && kind is not null)
            {
                exception = await ExceptionAsync(e, eventId, eventDate, decision!, punch.Reason, now, ct).ConfigureAwait(false);
            }

            // S1.81b (CR-199 Part B, R-1937): the only place a work-time trail begins: a check-in on the person's own phone that is stored and no duplicate (one held for review too), in this transaction.
            var trail = !duplicate && punch.Direction == AttendanceDirections.In
                ? await trails.OpenAsync(e, eventId, eventDate, capturedAt, phone.DeviceId, now, actor.UserId, ct).ConfigureAwait(false) : null;

            var outcome = duplicate ? ClientActionOutcome.Duplicate : decision?.Outcome == CaptureOutcome.InReview ? ClientActionOutcome.InReview : ClientActionOutcome.Accepted;
            var status = outcome switch { ClientActionOutcome.InReview => 202, ClientActionOutcome.Duplicate => 200, _ => 201 };
            var receipt = await actions.RecordAsync(tx.GetDbTransaction(), new ClientActionResult(outcome, status, eventId.ToString("D")), ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            var body = JsonSerializer.SerializeToNode(receipt, JsonSerializerOptions.Web)!.AsObject();
            body["punch"] = JsonSerializer.SerializeToNode(new
            {
                eventId,
                direction = punch.Direction,
                capturedAt,
                receivedAt = current.ReceivedAt,
                locationChecked = decision is not null,
                result = decision?.Result,
                distanceM = decision?.DistanceM,
                siteId = decision?.SiteId,
                flagged = exception is not null,
                exceptionId = exception?.Id,
                exceptionKind = exception?.Kind,
                review = exception?.Route,
                countsNow = exception is null || !LocationExceptionKinds.Holding.Contains(exception.Kind),
                duplicate,
            }, JsonSerializerOptions.Web);
            if (trail is not null)
            {
                body["trail"] = JsonSerializer.SerializeToNode(new { sessionId = trail.Id, openedAt = trail.OpenedAt, mustCloseAt = trail.MustCloseAt, closedAt = trail.ClosedAt }, JsonSerializerOptions.Web);
            }

            answer = new PeopleResult(status switch { 201 => PeopleOutcome.Created, 202 => PeopleOutcome.Pending, _ => PeopleOutcome.Done }, Body: body);
        }).ConfigureAwait(false);
        return answer!;
    }

    private async Task EvidenceAsync(Employment e, Guid eventId, DateOnly eventDate, DateTimeOffset capturedAt, LocationPunch punch, CurrentDeviceFacts phone, AppliedPolicy applied,
        Judged judged, int retentionMonths, int gridDecimals, IFieldEncryptor enc, DateTimeOffset now, CancellationToken ct)
    {
        // R-871: without a retention the position is not kept at all, only the verdict; with one it is sealed and kept until the retention day.
        var keep = judged.Position is not null && retentionMonths > 0;
        // S1.64c (R-979; FR-HRM-ATT-80): the kept copy is rounded to the policy's positionDecimals when it sets one; the verdict was worked out on the position as sent.
        var kept = keep ? LocationMapRules.Kept(judged.Position!, applied.Parsed.PositionDecimals) : null;
        byte[]? sealedPosition = kept is null ? null : LocationEvidenceCodec.Seal(kept, enc);
        DateOnly? until = keep ? LocationCaptureRules.RetentionUntil(eventDate, retentionMonths) : null;
        var cell = kept is not null && gridDecimals > 0 ? LocationCaptureRules.GridCell(kept, Math.Min(gridDecimals, applied.Parsed.PositionDecimals ?? gridDecimals)) : null;
        var flags = new JsonObject
        {
            ["mock_reported"] = judged.Facts.MockReported,
            ["mock_seen_on_device"] = judged.Facts.MockSeenOnDevice,
            ["clock_skew"] = judged.Facts.ClockFlagged,
            ["late_sync"] = judged.Facts.LateForReview,
            ["sent_later_said_online"] = judged.Facts.Offline && punch.Offline != true, // review S1.64b M3: the phone said online, the times say otherwise
        }.ToJsonString();
        var d = judged.Decision;
        var id = Guid.CreateVersion7(now);
        var accuracy = punch.LocationStatus == LocationStatuses.Ok ? punch.AccuracyM : null;
        var network = judged.Facts.Offline ? "offline" : "online";
        var reason = string.IsNullOrWhiteSpace(punch.Reason) ? null : punch.Reason.Trim();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            insert into hrm.location_evidence (id, company_id, event_id, event_date, employment_id, captured_at, device_time, received_at, position, accuracy_m, grid_cell,
                location_status, result, mode, policy_version_id, site_id, fence_id, distance_m, device_id, platform, app_version, network_status, risk_flags, reason,
                retention_until, created_at, created_by)
            values ({id}, {e.CompanyId}, {eventId}, {eventDate}, {e.Id}, {capturedAt}, {current.DeviceTime}, {current.ReceivedAt}, {sealedPosition}, {accuracy}, {cell},
                {punch.LocationStatus}, {d.Result}, {applied.Parsed.Mode}, {applied.VersionId}, {d.SiteId}, {d.FenceId}, {d.DistanceM}, {phone.DeviceId}, {phone.Platform},
                {phone.AppVersion}, {network}, {flags}::jsonb, {reason}, {until}, {now}, {actor.UserId})
            """, ct).ConfigureAwait(false);
    }

    private async Task<AttendanceException> ExceptionAsync(Employment e, Guid eventId, DateOnly eventDate, CaptureDecision d, string? reason, DateTimeOffset now, CancellationToken ct)
    {
        var row = new AttendanceException
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = e.CompanyId,
            EmploymentId = e.Id,
            WorkDate = eventDate,
            Kind = d.ExceptionKind!,
            Status = "open",
            EventId = eventId,
            EventDate = eventDate,
            Severity = d.Severity,
            Route = d.Route,
            DistanceM = d.DistanceM,
            Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
        };
        db.Add(row);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (d.Route is { } route)
        {
            var values = LocationExceptionReview.Values(row, e, route, await LocationExceptionReview.ReviewerAsync(approvers, e.Id, route, eventDate, ct).ConfigureAwait(false));
            var started = await workflow.StartAsync(new WorkflowStartRequest(LocationNames.ExceptionDocumentType, row.Id, e.CompanyId, e.UserRef is { } subject ? [subject] : [], values),
                db.Database.CurrentTransaction!.GetDbTransaction(), ct).ConfigureAwait(false);
            row.WorkflowInstanceId = started.InstanceId;
            row.RowVersion++;
        }

        applier.RaiseFor(LocationNames.ExceptionRaised, LocationNames.AggregateType, row.Id, now, actor.UserId, new Dictionary<string, object?>
        {
            ["exception_id"] = row.Id,
            ["employment_id"] = e.Id,
            ["company_id"] = e.CompanyId,
            ["user_id"] = e.UserRef,
            ["work_date"] = eventDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["kind"] = row.Kind,
            ["review"] = row.Route is not null,
            ["link"] = "/time/punch",
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return row;
    }

    private sealed record AppliedPolicy(Guid VersionId, AttendanceLocationPolicy Parsed);

    private sealed record Judged(CaptureDecision Decision, GeoPoint? Position, CaptureFacts Facts);
}

/// <summary>The sealed form of a punch's position (purpose <see cref="LocationNames.PositionPurpose"/>): JSON <c>{"lat": …, "lon": …}</c> at six decimals.</summary>
internal static class LocationEvidenceCodec
{
    public static byte[] Seal(GeoPoint point, IFieldEncryptor enc)
    {
        ArgumentNullException.ThrowIfNull(point);
        ArgumentNullException.ThrowIfNull(enc);
        var json = new JsonObject { ["lat"] = point.Latitude, ["lon"] = point.Longitude }.ToJsonString();
        return enc.Encrypt(Encoding.UTF8.GetBytes(json), LocationNames.PositionPurpose);
    }

    public static GeoPoint Open(byte[] sealedPosition, IFieldEncryptor enc)
    {
        ArgumentNullException.ThrowIfNull(enc);
        using var doc = JsonDocument.Parse(enc.Decrypt(sealedPosition, LocationNames.PositionPurpose));
        return new GeoPoint(doc.RootElement.GetProperty("lat").GetDecimal(), doc.RootElement.GetProperty("lon").GetDecimal());
    }
}
