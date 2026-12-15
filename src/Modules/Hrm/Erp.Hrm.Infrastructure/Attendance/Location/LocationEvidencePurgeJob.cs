using System.Data.Common;
using System.Globalization;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Privacy;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Attendance.Location;

/// <summary>
/// The daily job <c>hrm.location_evidence_purge</c> (slice S1.64c Build item 15; FR-HRM-ATT-77, FR-KRN-DOC-12, PRV-02; R-972). In order:
/// <list type="number">
/// <item>For each company, clears the sealed position and the grid cell of every phone punch whose <c>retention_until</c> is before the company's today, unless the person's
/// records are on legal hold (any of their files held, the rule of the privacy tools, KRN-DOC-04); the verdict, distance, site and times stay, so the row then reads as one
/// written while no retention was set (R-871). The database lets a row change only this way, once (<c>hrm.tg_location_evidence_purge</c>).</item>
/// <item>Removes whole monthly partitions of evidence older than the punches' own retention (<c>hrm.att.event_retention_years</c>, as <c>hrm.attendance_purge</c> does for
/// the punches) that hold no kept position (<c>hrm.drop_expired_location_evidence_partitions</c>); a month with a held position is kept.</item>
/// </list>
/// Counts per company go to the job log (the job's audit); a position, a cell or a person is never written to it. At most <see cref="Batch"/> rows per company and run, so a
/// first run over a long backlog finishes in parts.
/// </summary>
internal sealed class LocationEvidencePurgeJob(IClock clock) : IJobHandler
{
    public const string JobCode = "hrm.location_evidence_purge";

    /// <summary>The most rows cleared per company and run (a property so a test can make it small).</summary>
    internal static int Batch { get; set; } = 20_000;

    public string Code => JobCode;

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

        var companies = await db.Set<LocationEvidence>().AsNoTracking()
            .Where(v => v.Position != null && v.PurgedAt == null && v.RetentionUntil != null && v.RetentionUntil <= DateOnly.FromDateTime(now.UtcDateTime).AddDays(1))
            .Select(v => v.CompanyId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var total = 0;
        var heldTotal = 0;
        foreach (var company in companies.Order())
        {
            var today = await applier.TodayAsync(company, now, ct).ConfigureAwait(false);
            var due = await db.Set<LocationEvidence>().AsNoTracking()
                .Where(v => v.CompanyId == company && v.Position != null && v.PurgedAt == null && v.RetentionUntil != null && v.RetentionUntil < today)
                .Select(v => v.EmploymentId).Distinct().ToListAsync(ct).ConfigureAwait(false);
            var held = await HeldAsync(db, planner, due, actor, ct).ConfigureAwait(false);
            var allowed = due.Where(e => !held.Contains(e)).ToArray();
            var cleared = 0;
            if (allowed.Length > 0)
            {
                cleared = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    update hrm.location_evidence v set position = null, grid_cell = null, purged_at = {now}, purge_reason = 'retention'
                    where (v.id, v.event_date) in (
                        select id, event_date from hrm.location_evidence
                        where company_id = {company} and employment_id = any({allowed}) and position is not null and purged_at is null and retention_until < {today}
                        order by event_date, id
                        limit {Batch})
                    """, ct).ConfigureAwait(false);
            }

            var heldRows = held.Count == 0 ? 0 : await db.Set<LocationEvidence>().AsNoTracking()
                .CountAsync(v => v.CompanyId == company && held.Contains(v.EmploymentId) && v.Position != null && v.PurgedAt == null && v.RetentionUntil < today, ct).ConfigureAwait(false);
            total += cleared;
            heldTotal += heldRows;
            await job.LogAsync("info", string.Create(CultureInfo.InvariantCulture,
                $"company {company:D}: {cleared} position(s) cleared after their retention day; {heldRows} kept on legal hold ({held.Count} person(s))"), ct).ConfigureAwait(false);
        }

        var settings = services.GetRequiredService<ISettings>();
        var value = (await settings.GetAsync(HrmSettingKeys.HrmAttEventRetentionYears, new SettingContext(null, null), ct).ConfigureAwait(false)).Value;
        var years = value.ValueKind == System.Text.Json.JsonValueKind.Number && value.TryGetInt32(out var n) && n >= 1 ? n : 7;
        var cutoff = AttendancePurgeJob.Cutoff(DateOnly.FromDateTime(now.UtcDateTime), years);
        var dropped = new List<(string Name, long Rows)>();
        await job.CommitChunkAsync(async (connection, transaction, chunkCt) =>
        {
            dropped.Clear();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "select partition_name, row_count from hrm.drop_expired_location_evidence_partitions(@before)";
            var p = command.CreateParameter();
            p.ParameterName = "before";
            p.Value = cutoff;
            command.Parameters.Add(p);
            await using DbDataReader reader = await command.ExecuteReaderAsync(chunkCt).ConfigureAwait(false);
            while (await reader.ReadAsync(chunkCt).ConfigureAwait(false))
            {
                dropped.Add((reader.GetString(0), reader.GetInt64(1)));
            }
        }, null, 100m, ct).ConfigureAwait(false);
        foreach (var (name, rows) in dropped)
        {
            await job.LogAsync("info", string.Create(CultureInfo.InvariantCulture, $"{name}: dropped with {rows} evidence row(s), older than {years} year(s)"), ct).ConfigureAwait(false);
        }

        await job.LogAsync("info", string.Create(CultureInfo.InvariantCulture,
            $"{total} position(s) cleared, {heldTotal} kept on legal hold; {dropped.Count} month(s) of evidence removed (months ending on or before {cutoff:yyyy-MM-dd} qualify)"), ct).ConfigureAwait(false);
    }

    /// <summary>The employments whose person has any file under legal hold (the privacy tools' rule, KRN-DOC-04): their positions are kept.</summary>
    internal static async Task<HashSet<Guid>> HeldAsync(HrmDbContext db, PrivacyPlanner planner, IReadOnlyCollection<Guid> employments, Guid actor, CancellationToken ct)
    {
        var held = new HashSet<Guid>();
        if (employments.Count == 0)
        {
            return held;
        }

        var ids = employments.ToList();
        var persons = await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)).Select(e => new { e.Id, e.PersonId }).ToListAsync(ct).ConfigureAwait(false);
        foreach (var person in persons.GroupBy(p => p.PersonId))
        {
            var subject = await planner.SubjectAsync(person.Key, actor, ct).ConfigureAwait(false);
            if (subject is not null && await planner.HeldAsync(subject, ct).ConfigureAwait(false))
            {
                held.UnionWith(person.Select(p => p.Id));
            }
        }

        return held;
    }
}
