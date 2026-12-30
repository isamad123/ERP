using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Trails;
using Erp.Hrm.Contracts.Employments;
using Erp.Hrm.Contracts.Trails;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Attendance.Location;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Hrm.Infrastructure.Privacy;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Trails;

/// <summary>
/// The daily job <c>hrm.trail_sessions_close</c> (slice S1.81b; R-1937): a session whose latest end has passed without a check-out ends at that latest end and is flagged forgotten. Nothing was
/// ever stored after that end: this only writes down what the end was. X1 (R-3335): it also asks for a second person, once per version, where a rule or a unit one person made alone has come to name
/// more people than one person may assign; until that is approved the newcomers wait (<see cref="TrailCoverage.WaitingAsync"/>). A running session nobody's assignment covers any more ends too
/// (R-3336): whatever ends somebody's cover ends it at once, this is the second look. The log holds counts.
/// </summary>
internal sealed class TrailSessionsCloseJob(IClock clock) : IJobHandler
{
    public string Code => TrailNames.CloseJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var now = clock.UtcNow;
        var ended = await TrailEnding.CloseAsync(job.Services.GetRequiredService<HrmDbContext>(), s => s.ClosedAt == null && s.MustCloseAt <= now, now, TrailEnds.CheckOut, now,
            job.Services.GetRequiredService<ICurrentActor>().UserId, cancellationToken, forgotten: true).ConfigureAwait(false);
        await job.LogAsync("info", string.Create(CultureInfo.InvariantCulture, $"{ended} session(s) without a check-out ended at their latest end"), cancellationToken).ConfigureAwait(false);
        await CloseUncoveredAsync(job, now, cancellationToken).ConfigureAwait(false);
        var asked = await AskAsync(job, now, cancellationToken).ConfigureAwait(false);
        await job.LogAsync("info", string.Create(CultureInfo.InvariantCulture, $"{asked} assignment(s) that have grown sent to a second person"), cancellationToken).ConfigureAwait(false);
    }

    private async Task CloseUncoveredAsync(IJobExecution job, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var context = new DocumentJobContext(job, clock);
        foreach (var company in await job.Services.GetRequiredService<HrmDbContext>().Set<TrailSession>().AsNoTracking().Where(s => s.ClosedAt == null).Select(s => s.CompanyId).Distinct().OrderBy(c => c)
            .ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                var (db, applier) = context.Open(connection);
                await using var _ = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                await new TrailCoverage(db, job.Services.GetRequiredService<IOrgStructure>()).CloseAsync(company, await applier.ZoneAsync(company, ct).ConfigureAwait(false), now, now, context.Actor, ct).ConfigureAwait(false);
            }, null, null, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<int> AskAsync(IJobExecution job, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var context = new DocumentJobContext(job, clock);
        var held = job.Services.GetRequiredService<IHeldChanges>();
        var companies = await job.Services.GetRequiredService<HrmDbContext>().Set<TrailAssignment>().AsNoTracking()
            .Where(a => a.WithdrawnAt == null && a.EndedAt == null && a.ApprovedBy == null && a.GrowthAskedAt == null && a.TargetKind != TrailTargets.Employees).Select(a => a.CompanyId).Distinct().OrderBy(c => c)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var asked = 0;
        foreach (var company in companies)
        {
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                var (db, applier) = context.Open(connection);
                await using var _ = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                var today = await context.TodayAsync(applier, company, ct).ConfigureAwait(false);
                var tomorrow = today.AddDays(1);
                var coverage = new TrailCoverage(db, job.Services.GetRequiredService<IOrgStructure>());
                var rows = await db.Set<TrailAssignment>().AsNoTracking()
                    .Where(a => a.CompanyId == company && a.WithdrawnAt == null && a.EndedAt == null && a.ApprovedBy == null && a.GrowthAskedAt == null && a.TargetKind != TrailTargets.Employees
                        && a.ValidFrom <= today && a.ValidTo > tomorrow && !db.Set<TrailAssignment>().Any(n => n.SeriesId == a.SeriesId && n.VersionNo > a.VersionNo && n.WithdrawnAt == null))
                    .OrderBy(a => a.CreatedAt).ToListAsync(ct).ConfigureAwait(false);
                await coverage.KeepFirstAsync(rows, now, context.Actor, ct).ConfigureAwait(false);
                foreach (var version in await coverage.ReadAsync(rows, ct).ConfigureAwait(false))
                {
                    var named = await coverage.NamedAsync(company, version, today, ct).ConfigureAwait(false);
                    var row = rows.First(r => r.Id == version.Id);
                    if (named.Exists(p => p.User == version.Maker) || (await coverage.WaitingAsync(company, version, named, today, ct).ConfigureAwait(false)).Count == 0
                        || (await held.PendingAsync(TrailNames.AssignKind, row.SeriesId, ct).ConfigureAwait(false)).Count > 0)
                    {
                        continue; // nobody waits, somebody is asked already, or the maker has come under it: then they make no request about themselves (R-1932)
                    }

                    var plan = new TrailAssignmentPlan(row.SeriesId, company, row.Id, row.RowVersion, row.TargetKind, [], row.Rule?.RootElement, row.OrgUnitId, row.IncludeSubUnits, tomorrow, row.ValidTo!.Value, row.Reason, version.Maker);
                    await held.SubmitAsync(new HeldChangeRequest(TrailNames.AssignKind, TrailAssignmentAccess.Scope.Resource, row.SeriesId, JsonSerializer.Serialize(plan, JsonSerializerOptions.Web), row.Reason), transaction, ct).ConfigureAwait(false);
                    await db.Database.ExecuteSqlInterpolatedAsync($"update hrm.trail_assignments set growth_asked_at = {now} where id = {row.Id}", ct).ConfigureAwait(false);
                    asked++;
                }
            }, null, null, cancellationToken).ConfigureAwait(false);
        }

        return asked;
    }
}

/// <summary>
/// The daily job <c>hrm.trail_purge</c> (slice S1.81b; R-1940). For each company it clears the positions whose last day has passed, and those the company's rules in force would no longer keep
/// (a shorter period applies to what is already there), except of a person on legal hold (the privacy tools' rule, KRN-DOC-04). Then it drops the months older than the longest period any
/// version of the rules ever gave, when no position is left in them. It works in batches of <see cref="Batch"/>, each its own transaction, one per company in turn until every company is done or
/// <see cref="Budget"/> is used up (R-2153); then the next night goes on, the log says how many are left, and nobody but the person is shown them meanwhile (<see cref="TrailViews"/>). The log
/// holds counts per company, never a person or a position.
/// </summary>
internal sealed class TrailPurgeJob(IClock clock) : IJobHandler
{
    /// <summary>The most positions cleared in one transaction (a property so a test can make it small).</summary>
    internal static int Batch { get; set; } = 20_000;

    /// <summary>How long a run clears positions before it leaves the rest to the next one: well inside the job's time limit of 30 minutes.</summary>
    internal static TimeSpan Budget { get; set; } = TimeSpan.FromMinutes(20);

    private sealed record Work(Guid Company, DateOnly Today, DateOnly Shortest, Guid[] Allowed, int Held)
    {
        public long Cleared { get; set; }

        public bool Done { get; set; }
    }

    public string Code => TrailNames.PurgeJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var ct = cancellationToken;
        var services = job.Services;
        var db = services.GetRequiredService<HrmDbContext>();
        var applier = services.GetRequiredService<EmploymentApplier>();
        var planner = services.GetRequiredService<PrivacyPlanner>();
        var actor = services.GetRequiredService<ICurrentActor>().UserId;
        var now = clock.UtcNow;
        var policies = await db.Set<TrailPolicy>().AsNoTracking().Select(p => new { p.CompanyId, p.VersionNo, p.RetentionDays }).ToListAsync(ct).ConfigureAwait(false);
        var started = Stopwatch.GetTimestamp();
        var work = new List<Work>();
        foreach (var company in policies.GroupBy(p => p.CompanyId).OrderBy(g => g.Key))
        {
            var today = await applier.TodayAsync(company.Key, now, ct).ConfigureAwait(false);
            var shortest = today.AddDays(-company.MaxBy(p => p.VersionNo)!.RetentionDays); // a point of an earlier day is older than today's rules keep it
            var due = await db.Set<TrailPoint>().AsNoTracking().Where(p => p.CompanyId == company.Key && p.Position != null && (p.RetentionUntil < today || p.SessionDate < shortest))
                .Select(p => p.EmploymentId).Distinct().ToListAsync(ct).ConfigureAwait(false);
            var held = await LocationEvidencePurgeJob.HeldAsync(db, planner, due, actor, ct).ConfigureAwait(false);
            work.Add(new Work(company.Key, today, shortest, [.. due.Where(e => !held.Contains(e))], held.Count) { Done = held.Count == due.Count });
        }

        // One batch per company in turn, so a large company never keeps the others waiting.
        while (work.Exists(w => !w.Done) && Stopwatch.GetElapsedTime(started) < Budget)
        {
            foreach (var w in work.Where(w => !w.Done))
            {
                var cleared = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    update hrm.trail_points p set position = null, purged_at = {now}, purge_reason = case when p.retention_until < {w.Today} then 'retention' else 'retention_shortened' end
                    where (p.id, p.session_date) in (
                        select id, session_date from hrm.trail_points
                        where company_id = {w.Company} and employment_id = any({w.Allowed}) and position is not null and (retention_until < {w.Today} or session_date < {w.Shortest})
                        order by session_date, id
                        limit {Batch})
                    """, ct).ConfigureAwait(false);
                w.Cleared += cleared;
                w.Done = cleared < Batch;
            }
        }

        foreach (var w in work)
        {
            var left = w.Done ? 0 : await db.Set<TrailPoint>().AsNoTracking().LongCountAsync(p => p.CompanyId == w.Company && w.Allowed.Contains(p.EmploymentId) && p.Position != null
                && (p.RetentionUntil < w.Today || p.SessionDate < w.Shortest), ct).ConfigureAwait(false);
            await job.LogAsync(left > 0 ? "warning" : "info", string.Create(CultureInfo.InvariantCulture,
                $"company {w.Company:D}: {w.Cleared} position(s) cleared; {left} left for the next run; {w.Held} person(s) kept on legal hold"), ct).ConfigureAwait(false);
        }

        if (policies.Count == 0)
        {
            return;
        }

        var before = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-policies.Max(p => p.RetentionDays) - 1);
        var dropped = new List<(string Name, long Rows)>();
        await job.CommitChunkAsync(async (connection, transaction, chunkCt) =>
        {
            dropped.Clear();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "select partition_name, row_count from hrm.drop_expired_trail_point_partitions(@before)";
            var parameter = command.CreateParameter();
            (parameter.ParameterName, parameter.Value) = ("before", before);
            command.Parameters.Add(parameter);
            await using DbDataReader reader = await command.ExecuteReaderAsync(chunkCt).ConfigureAwait(false);
            while (await reader.ReadAsync(chunkCt).ConfigureAwait(false))
            {
                dropped.Add((reader.GetString(0), reader.GetInt64(1)));
            }
        }, null, 100m, ct).ConfigureAwait(false);
        foreach (var (name, rows) in dropped)
        {
            await job.LogAsync("info", string.Create(CultureInfo.InvariantCulture, $"{name}: dropped with {rows} row(s) without a position"), ct).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// The consumer <c>hrm.trail_device_ends</c> (slice S1.81b; R-1937, R-1946): a trail runs only while the phone it started on is signed in. A sign-out on the phone, or all of a person's
/// sign-ins ended by an administrator, ends the session as <c>sign_out</c>; a blocked or revoked phone (a wipe, a leaver) as <c>device_ended</c>, at the time it happened. A browser's sign-out
/// means nothing here. Runs once per event in the dispatcher's transaction.
/// </summary>
internal sealed class TrailDeviceEndsConsumer(IServiceProvider services, IClock clock) : IEventConsumer
{
    public string Name => TrailNames.DeviceEndsConsumer;

    public bool Accepts(string eventType) => eventType is PhoneSessionEvents.SessionsRevoked or PhoneSessionEvents.DeviceBlocked or PhoneSessionEvents.DeviceRevoked;

    public async Task HandleAsync(OutboxEvent message, DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var ct = cancellationToken;
        var (user, phone) = ((Guid?)null, (Guid?)null);
        if (message.EventType != PhoneSessionEvents.SessionsRevoked)
        {
            phone = message.AggregateId;
        }
        else if (Id(message.Payload, "device") is { } device)
        {
            phone = device;
        }
        else if (Id(message.Payload, "session") is null)
        {
            user = message.AggregateId; // every sign-in of the person
        }
        else
        {
            return; // a browser's
        }

        await using var db = new HrmDbContext(services.GetRequiredService<DbContextOptions<HrmDbContext>>());
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
        var reason = message.EventType == PhoneSessionEvents.SessionsRevoked ? TrailEnds.SignOut : TrailEnds.DeviceEnded;
        var actor = Id(message.Headers, "actor") ?? Guid.Empty;
        await TrailEnding.CloseAsync(db, s => phone != null ? s.DeviceId == phone : db.Set<Employment>().Any(e => e.Id == s.EmploymentId && e.UserRef == user), message.OccurredAt, reason, clock.UtcNow, actor, ct)
            .ConfigureAwait(false);
    }

    private static Guid? Id(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var id) ? id : null;
}

/// <summary>
/// The consumer <c>hrm.trail_cover_ends</c> (X1, R-3336): somebody hired into, or moved to or from, a unit or a rule can end the cover of others or their own, and a unit moved to another place that
/// of everybody in it. It ends the sessions nobody's assignment covers from the time of the change on, also one checked out of before the event came, so what was recorded before stays and nothing
/// after it is kept. Runs once per event in the dispatcher's transaction; a hire or a move that can touch no session, as in an import of many people, reads nobody else.
/// </summary>
internal sealed class TrailCoverEndsConsumer(IServiceProvider services, IClock clock) : IEventConsumer
{
    public string Name => TrailNames.CoverEndsConsumer;

    public bool Accepts(string eventType) => eventType is EmploymentEvents.EmployeeHired or EmploymentEvents.EmployeeChanged or OrgEvents.UnitMoved;

    public async Task HandleAsync(OutboxEvent message, DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var ct = cancellationToken;
        if (!message.Payload.TryGetProperty("companyId", out var value) || !value.TryGetGuid(out var company))
        {
            return;
        }

        await using var db = new HrmDbContext(services.GetRequiredService<DbContextOptions<HrmDbContext>>());
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
        var at = message.OccurredAt;
        if (!await db.Set<TrailSession>().AnyAsync(s => s.CompanyId == company && s.OpenedAt <= at && (s.ClosedAt == null || s.ClosedAt > at), ct).ConfigureAwait(false))
        {
            return; // nobody was recorded then: the ordinary case
        }

        var zone = await new EmploymentApplier(db, services.GetRequiredService<ISettings>(), PolicyResolver.For(db, services)).ZoneAsync(company, ct).ConfigureAwait(false);
        await new TrailCoverage(db, services.GetRequiredService<IOrgStructure>()).CloseAsync(company, zone, at, clock.UtcNow, services.GetRequiredService<ICurrentActor>().UserId, ct,
            about: message.EventType == OrgEvents.UnitMoved ? null : message.AggregateId).ConfigureAwait(false);
    }
}
