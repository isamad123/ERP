using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Trails;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Geo;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Trails;

/// <summary>
/// The mobile command <c>hrm.trail.points</c> (slice S1.81b, CR-199 Part B; R-1938, R-1939): the one way a position of a trail enters. The phone is never trusted for authority: the company's
/// switch, licence, rules and notice, the person's assignment and consent and the session's window are asked again for every batch, and every point is judged by <see cref="TrailPointRules"/>, by the switch, the notice and the assignment as they stood when it was captured (R-2150).
/// What passes is stored sealed, the rest is counted by reason and forgotten. The points, the gaps, the session's counts and the receipt are one transaction, so a batch sent twice stores
/// nothing twice. No position is written to a log, an error, the receipt or the answer.
/// </summary>
internal sealed class TrailIngestion(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    ICurrentClientAction current,
    IClientActions actions,
    ICurrentDevice device,
    IGeoService geo,
    IOrgStructure org,
    IFieldEncryptorProvider keys,
    EmploymentApplier applier,
    TrailGate gate) : ITrailIngestion
{
    public async Task<PeopleResult> ReceiveAsync(TrailBatch batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(AttendancePermissions.Punch, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (await device.FactsAsync(ct).ConfigureAwait(false) is not { } phone)
        {
            return PeopleResult.Forbidden(TrailErrors.PhoneOnly);
        }

        if (!current.IsPresent || string.IsNullOrEmpty(current.Key))
        {
            return PeopleResult.Invalid(TrailErrors.KeyRequired);
        }

        var points = batch.Points ?? [];
        var gaps = batch.Gaps ?? [];
        if (points.Count > TrailPointRules.MaxPoints || gaps.Count > TrailPointRules.MaxGaps)
        {
            return PeopleResult.Invalid(TrailErrors.BatchTooLarge);
        }

        if (points.Count + gaps.Count == 0 || points.Any(p => !Valid(p)) || gaps.Any(g => !Valid(g)))
        {
            return PeopleResult.Invalid(TrailErrors.BatchInvalid); // names no value: a refusal never repeats a position
        }

        // The session of this person and this phone; anything else is answered like one that does not exist.
        var session = batch.SessionId is not { } id ? null : await db.Set<TrailSession>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == id && s.DeviceId == phone.DeviceId, ct).ConfigureAwait(false);
        var person = session is null ? null : await db.Set<Employment>().AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == session.EmploymentId && e.UserRef == actor.UserId && TrailRows.Working.Contains(e.Status), ct).ConfigureAwait(false);
        if (session is null || person is null)
        {
            return PeopleResult.Conflict(TrailErrors.SessionUnknown);
        }

        var company = await gate.StateAsync(session.CompanyId, ct).ConfigureAwait(false);
        if (!company.Records)
        {
            return await RefuseAllAsync(session, TrailErrors.Off, points.Count, ct).ConfigureAwait(false);
        }

        var decisions = await TrailRows.DecisionsAsync(db, person.Id, ct).ConfigureAwait(false);
        if (decisions.Count == 0 || decisions[^1].Decision != TrailDecisions.Accepted)
        {
            return await RefuseAllAsync(session, TrailErrors.NoConsent, points.Count, ct).ConfigureAwait(false); // declined or withdrawn since: also what the phone still held (R-1936)
        }

        return await StoreAsync(session.Id, person, phone, points, gaps, decisions, ct).ConfigureAwait(false);
    }

    private async Task<PeopleResult> StoreAsync(Guid sessionId, Employment person, CurrentDeviceFacts phone, IReadOnlyList<TrailPointWrite> points, IReadOnlyList<TrailGapWrite> gaps,
        List<(int Version, string Decision, DateTimeOffset At)> decisions, CancellationToken ct)
    {
        // The phone's clock difference, as the receipt filter worked it out for the batch, taken out of every time in it.
        var shift = current.CapturedAt is { } said ? current.EffectiveCaptureAt - said : current.DeviceTime is { } clockSaid ? current.ReceivedAt - clockSaid : TimeSpan.Zero;
        var captures = points.Select(p => new TrailCapture(Micro(p.At!.Value + shift), new GeoPoint(Math.Round(p.Latitude!.Value, 6), Math.Round(p.Longitude!.Value, 6)), Math.Round(p.AccuracyM!.Value, 2), p.Mock == true)).ToList();
        var reports = gaps.Select(g => new TrailGapReport(g.Kind!, Micro(g.From!.Value + shift), Micro(g.To!.Value + shift))).ToList();
        var zone = await applier.ZoneAsync(person.CompanyId, ct).ConfigureAwait(false);
        var risky = phone.RiskSignals.Count > 0;
        var enc = await keys.GetAsync(ct).ConfigureAwait(false);
        PeopleResult? answer = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            // The session's row is held while its points are judged, so an end that arrives meanwhile comes before or after, never in between.
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.trail_sessions where id = {sessionId} for update", ct).ConfigureAwait(false);
            var session = await db.Set<TrailSession>().AsNoTracking().FirstAsync(s => s.Id == sessionId, ct).ConfigureAwait(false);
            var policy = await db.Set<TrailPolicy>().AsNoTracking().FirstAsync(p => p.Id == session.PolicyId, ct).ConfigureAwait(false);
            var rules = TrailRows.Recording(policy);
            var now = clock.UtcNow;
            var window = new TrailSpan(session.OpenedAt, session.ClosedAt ?? session.MustCloseAt);

            var pauses = await db.Set<TrailGap>().AsNoTracking()
                .Where(g => g.EmploymentId == person.Id && g.Kind == TrailGapKinds.Pause && db.Set<TrailSession>().Any(s => s.Id == g.SessionId && s.SessionDate == session.SessionDate))
                .Select(g => new { g.SessionId, g.FromAt, g.ToAt }).ToListAsync(ct).ConfigureAwait(false);
            var known = await db.Set<TrailGap>().AsNoTracking().Where(g => g.SessionId == session.Id).Select(g => g.FromAt).ToListAsync(ct).ConfigureAwait(false);
            var gapVerdict = TrailPointRules.Gaps(reports.Where(r => !known.Contains(r.From < window.From ? window.From : r.From)), window, current.ReceivedAt, rules, pauses.Count);
            if (gapVerdict.PermissionLostAt is { } lost && lost < window.To)
            {
                window = window with { To = lost }; // R-1937: without the phone's permission the session is over from then on
            }

            var assigned = (await new TrailCoverage(db, org).OfAsync(person, session.SessionDate, zone, ct, session).ConfigureAwait(false)).Select(c => c.Span).ToList();
            var consented = TrailRules.Consent(await TrailRows.NoticesAsync(db, session.CompanyId, ct).ConfigureAwait(false), decisions,
                await TrailRows.AskedAgainAsync(db, session.CompanyId, ct).ConfigureAwait(false));
            var switchedOn = await gate.OnAsync(session.CompanyId, window.From, window.To < now ? window.To : now, ct).ConfigureAwait(false);
            var storedTimes = await db.Set<TrailPoint>().AsNoTracking().Where(p => p.SessionId == session.Id && p.SessionDate == session.SessionDate).Select(p => p.CapturedAt).ToListAsync(ct).ConfigureAwait(false);
            var storedToday = await db.Set<TrailSession>().AsNoTracking().Where(s => s.EmploymentId == person.Id && s.SessionDate == session.SessionDate).SumAsync(s => s.PointsCount, ct).ConfigureAwait(false);
            var until = session.SessionDate.AddDays(Math.Min(rules.RetentionDays, (await TrailRows.PolicyAsync(db, session.CompanyId, ct).ConfigureAwait(false))!.RetentionDays));
            var facts = new TrailBatchFacts(window, current.ReceivedAt, switchedOn, assigned, consented, await TrailRows.BreaksAsync(db, session, ct).ConfigureAwait(false),
                [.. pauses.Where(p => p.SessionId == session.Id).Select(p => new TrailSpan(p.FromAt, p.ToAt)), .. gapVerdict.Pauses], rules, storedToday, storedTimes,
                await LastBeforeAsync(session, captures, enc, ct).ConfigureAwait(false), Expired: until < await applier.TodayAsync(session.CompanyId, now, ct).ConfigureAwait(false));
            var verdict = TrailPointRules.Judge(captures, facts, geo.Distance);

            await InsertAsync(session, verdict.Stored, gapVerdict.Stored, risky, until, enc, now, ct).ConfigureAwait(false);
            var refused = verdict.Refused.Values.Sum();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                update hrm.trail_sessions set points_count = points_count + {verdict.Stored.Count}, refused_count = refused_count + {refused}, updated_at = {now}, updated_by = {actor.UserId},
                    row_version = row_version + 1 where id = {session.Id}
                """, ct).ConfigureAwait(false);
            foreach (var pause in gapVerdict.Pauses)
            {
                await TrailEnding.ClearAsync(db, session.Id, session.SessionDate, pause.From, pause.To, now, ct).ConfigureAwait(false); // R-2154: a pause learnt of later clears what lies in it
            }

            if (gapVerdict.PermissionLostAt is { } from)
            {
                await TrailEnding.CloseAsync(db, s => s.Id == sessionId, from, TrailEnds.PermissionRemoved, now, actor.UserId, ct).ConfigureAwait(false);
            }

            var after = await db.Set<TrailSession>().AsNoTracking().FirstAsync(s => s.Id == sessionId, ct).ConfigureAwait(false);
            var receipt = await actions.RecordAsync(tx.GetDbTransaction(), ClientActionResult.Accepted($"stored={verdict.Stored.Count};refused={refused}"), ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            answer = new PeopleResult(PeopleOutcome.Done, Body: Body(receipt, after, verdict.Stored.Count, Merge(verdict.Refused, gapVerdict.Refused), now));
        }).ConfigureAwait(false);
        return answer!;
    }

    /// <summary>
    /// The batch is refused whole because nothing may be recorded for this person now: the points are counted, none is kept, and the refusal is the receipt, so the phone drops what it holds.
    /// </summary>
    private async Task<PeopleResult> RefuseAllAsync(TrailSession session, string error, int points, CancellationToken ct)
    {
        ClientActionReceipt? receipt = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync($"update hrm.trail_sessions set refused_count = refused_count + {points} where id = {session.Id}", ct).ConfigureAwait(false);
            receipt = await actions.RecordAsync(tx.GetDbTransaction(), new ClientActionResult(ClientActionOutcome.Rejected, 409, $"stored=0;refused={points}", error), ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
        return PeopleResult.Conflict(error, new Dictionary<string, object?> { ["receipt"] = receipt });
    }

    private async Task<TrailCapture?> LastBeforeAsync(TrailSession session, List<TrailCapture> captures, IFieldEncryptor enc, CancellationToken ct)
    {
        if (captures.Count == 0)
        {
            return null;
        }

        var first = captures.Min(c => c.At);
        var last = await db.Set<TrailPoint>().AsNoTracking().Where(p => p.SessionId == session.Id && p.SessionDate == session.SessionDate && p.CapturedAt < first && p.Position != null)
            .OrderByDescending(p => p.CapturedAt).Select(p => new { p.CapturedAt, p.Position, p.AccuracyM, p.MockReported }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return last is null ? null : new TrailCapture(last.CapturedAt, TrailPositionCodec.Open(last.Position!, enc), last.AccuracyM, last.MockReported);
    }

    private async Task InsertAsync(TrailSession session, IReadOnlyList<TrailCapture> points, IReadOnlyList<TrailGapReport> gaps, bool risky, DateOnly until, IFieldEncryptor enc, DateTimeOffset now, CancellationToken ct)
    {
        if (points.Count > 0)
        {
            var connection = (NpgsqlConnection)db.Database.GetDbConnection();
            await using var command = new NpgsqlCommand("""
                insert into hrm.trail_points (id, company_id, session_id, employment_id, session_date, captured_at, received_at, position, accuracy_m, mock_reported, device_risk, retention_until, created_at, created_by)
                select t.id, $5, $6, $7, $8, t.at, $9, t.position, t.accuracy, t.mock, $10, $11, $12, $13
                from unnest($1::uuid[], $2::timestamptz[], $3::bytea[], $4::numeric[], $14::boolean[]) as t(id, at, position, accuracy, mock)
                """, connection, (NpgsqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction());
            object[] values =
            [
                points.Select(_ => Guid.CreateVersion7(now)).ToArray(), points.Select(p => p.At).ToArray(), points.Select(p => TrailPositionCodec.Seal(p.Position, enc)).ToArray(),
                points.Select(p => p.AccuracyM).ToArray(), session.CompanyId, session.Id, session.EmploymentId, session.SessionDate, current.ReceivedAt, risky, until, now, actor.UserId,
                points.Select(p => p.Mock).ToArray(),
            ];
            foreach (var value in values)
            {
                command.Parameters.Add(new NpgsqlParameter { Value = value });
            }

            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        foreach (var gap in gaps)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                insert into hrm.trail_gaps (id, company_id, session_id, employment_id, kind, from_at, to_at, created_at, created_by)
                values ({Guid.CreateVersion7(now)}, {session.CompanyId}, {session.Id}, {session.EmploymentId}, {gap.Kind}, {gap.From}, {gap.To}, {now}, {actor.UserId})
                on conflict (session_id, kind, from_at) do nothing
                """, ct).ConfigureAwait(false);
        }
    }

    private static JsonObject Body(ClientActionReceipt receipt, TrailSession session, int stored, IReadOnlyDictionary<string, int> refused, DateTimeOffset now)
    {
        var body = JsonSerializer.SerializeToNode(receipt, JsonSerializerOptions.Web)!.AsObject();
        body["trail"] = JsonSerializer.SerializeToNode(new
        {
            sessionId = session.Id,
            stored,
            refused,
            open = TrailRules.Over(session.ClosedAt, session.MustCloseAt, now) is null,
            mustCloseAt = session.MustCloseAt,
            closedAt = session.ClosedAt,
            closeReason = session.CloseReason,
        }, JsonSerializerOptions.Web);
        return body;
    }

    private static SortedDictionary<string, int> Merge(IReadOnlyDictionary<string, int> a, IReadOnlyDictionary<string, int> b)
    {
        var all = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var (key, count) in a.Concat(b))
        {
            all[key] = all.GetValueOrDefault(key) + count;
        }

        return all;
    }

    /// <summary>The database keeps microseconds: a time is compared as it is stored.</summary>
    private static DateTimeOffset Micro(DateTimeOffset at) => new(at.UtcTicks - (at.UtcTicks % TimeSpan.TicksPerMicrosecond), TimeSpan.Zero);

    /// <summary>A time a phone can mean at all; anything else is no time (and could not be moved by the clock difference).</summary>
    private static bool Sane(DateTimeOffset at) => at.Year is > 2000 and < 2200;

    private static bool Valid(TrailPointWrite? p) => p is { At: { } at, Latitude: >= -90m and <= 90m, Longitude: >= -180m and <= 180m, AccuracyM: >= 0m and <= 100_000m } && Sane(at);

    private static bool Valid(TrailGapWrite? g) => g is { Kind: { } kind, From: { } from, To: { } to } && TrailGapKinds.All.Contains(kind, StringComparer.Ordinal) && to >= from && Sane(from) && Sane(to);
}
