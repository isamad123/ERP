using System.Globalization;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Attendance.Location.Journeys;

/// <summary>
/// The job <c>hrm.field_journey_days</c> (every 15 minutes; slice S1.81a, review S1.81 M1 and L5, R-1993, R-1998). For each company with assignments, once per company day: writes down who
/// is covered by which version on the day that has just begun (<c>hrm.field_journey_days</c>, <c>hrm.field_journey_day_people</c>, append-only), so a detail corrected later neither opens nor
/// closes that day; and tells each person whose journeys start, go on under another version or end, compared with the day recorded before. A day the job did not reach is not filled in
/// later: people's details of that day are no longer known for certain, so a rule or a unit covers nobody on it. The record and its notices are one transaction per company, and the unique
/// company day makes a second run write nothing. The log holds counts only. X1 (R-3335): with the day it also asks for a second person where a rule or a unit one person made alone has come to name more
/// people than one person may assign.
/// </summary>
internal sealed class FieldJourneyDaysJob(IClock clock) : IJobHandler
{
    public string Code => LocationNames.JourneyDaysJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new DocumentJobContext(job, clock);
        var companies = await job.Services.GetRequiredService<HrmDbContext>().Set<FieldJourney>().AsNoTracking().Select(j => j.CompanyId).Distinct().OrderBy(c => c)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var (days, people, told, asked) = (0, 0, 0, 0);
        foreach (var company in companies)
        {
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                var (db, applier) = context.Open(connection);
                await using var _ = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                var today = await context.TodayAsync(applier, company, ct).ConfigureAwait(false);
                if (await db.Set<FieldJourneyDay>().AnyAsync(d => d.CompanyId == company && d.WorkDate == today, ct).ConfigureAwait(false))
                {
                    return;
                }

                var coverage = new FieldJourneyCoverage(db, job.Services.GetRequiredService<IOrgStructure>(), new AttendanceSettingReader(context.Settings));
                asked += await AskAsync(job.Services.GetRequiredService<IHeldChanges>(), db, coverage, company, today, context.Now, context.Actor, transaction, ct).ConfigureAwait(false);
                var pairs = await coverage.PairsAsync(company, today, today, ct).ConfigureAwait(false);
                var last = await db.Set<FieldJourneyDay>().AsNoTracking().Where(d => d.CompanyId == company && d.WorkDate < today).OrderByDescending(d => d.WorkDate)
                    .Select(d => (Guid?)d.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
                var before = (last is null ? [] : await db.Set<FieldJourneyDayPeople>().AsNoTracking().Where(p => p.CompanyId == company && p.DayId == last)
                    .Select(p => new { p.EmploymentId, p.JourneyId }).ToListAsync(ct).ConfigureAwait(false)).ToLookup(p => p.EmploymentId, p => p.JourneyId);
                if (pairs.Count == 0 && before.Count == 0
                    && !await db.Set<FieldJourney>().AnyAsync(j => j.CompanyId == company && j.WithdrawnAt == null && j.ValidFrom <= today && (j.ValidTo == null || j.ValidTo > today), ct).ConfigureAwait(false))
                {
                    return; // nothing runs and nothing ended: no empty day is written for ever
                }

                // Two workers never record one day twice: the second waits for the unique company day and then writes nothing.
                var id = Guid.CreateVersion7(context.Now);
                if (await db.Database.ExecuteSqlInterpolatedAsync($"""
                    insert into hrm.field_journey_days (id, company_id, work_date, created_at, created_by) values ({id}, {company}, {today}, {context.Now}, {context.Actor})
                    on conflict (company_id, work_date) do nothing
                    """, ct).ConfigureAwait(false) == 0)
                {
                    return;
                }

                db.AddRange(pairs.Select(p => new FieldJourneyDayPeople
                {
                    Id = Guid.CreateVersion7(context.Now), CompanyId = company, DayId = id, EmploymentId = p.Employment, JourneyId = p.Version, CreatedAt = context.Now, CreatedBy = context.Actor,
                }));
                var now = pairs.ToLookup(p => p.Employment, p => p.Version);
                var turned = now.Select(g => g.Key).Union(before.Select(g => g.Key))
                    .Select(e => (Employment: e, Turn: FieldJourneyRules.Turn(before[e].ToHashSet(), now[e].ToHashSet()))).Where(t => t.Turn.Tell).ToDictionary(t => t.Employment, t => t.Turn.Started);
                var ids = turned.Keys.ToList();
                foreach (var person in await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id) && e.UserRef != null).Select(e => new { e.Id, e.UserRef }).ToListAsync(ct).ConfigureAwait(false))
                {
                    var started = turned[person.Id];
                    applier.RaiseFor(started switch { true => LocationNames.JourneyStarted, false => LocationNames.JourneyEnded, null => LocationNames.JourneyChanged },
                        "hrm.field_journey_days", id, context.Now, context.Actor, new Dictionary<string, object?>
                        {
                            ["company_id"] = company,
                            ["user_id"] = person.UserRef,
                            ["day"] = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                            ["link"] = "/me/locations",
                        });
                    told++;
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                days++;
                people += now.Count;
            }, null, null, cancellationToken).ConfigureAwait(false);
        }

        await job.LogAsync("info", string.Create(CultureInfo.InvariantCulture, $"company days recorded: {days}; people covered: {people}; people told: {told}; second persons asked: {asked}"), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks once per version (<c>growth_asked_at</c>): the version again, unchanged, from tomorrow, held for a second person in the name of whoever made it. Until it is approved the newcomers wait
    /// (<see cref="FieldJourneyCoverage.WaitingAsync"/>).
    /// </summary>
    private static async Task<int> AskAsync(IHeldChanges held, HrmDbContext db, FieldJourneyCoverage coverage, Guid company, DateOnly today, DateTimeOffset now, Guid actor, System.Data.Common.DbTransaction transaction, CancellationToken ct)
    {
        var tomorrow = today.AddDays(1);
        var rows = await db.Set<FieldJourney>().AsNoTracking()
            .Where(j => j.CompanyId == company && j.WithdrawnAt == null && j.ApprovedBy == null && j.TargetKind != FieldJourneyTargets.Employees && j.GrowthAskedAt == null && j.ValidFrom <= today
                && (j.ValidTo == null || j.ValidTo > tomorrow) && !db.Set<FieldJourney>().Any(n => n.SeriesId == j.SeriesId && n.VersionNo > j.VersionNo && n.WithdrawnAt == null))
            .OrderBy(j => j.CreatedAt).ToListAsync(ct).ConfigureAwait(false);
        await coverage.KeepFirstAsync(rows, now, actor, ct).ConfigureAwait(false);
        var asked = 0;
        foreach (var version in await coverage.ReadAsync(rows, ct).ConfigureAwait(false))
        {
            var named = await coverage.NamedAsync(company, version, today, ct).ConfigureAwait(false);
            var row = rows.First(r => r.Id == version.Id);
            if (named.Exists(p => p.User == version.Maker) || (await coverage.WaitingAsync(company, version, named, today, ct).ConfigureAwait(false)).Count == 0
                || (await held.PendingAsync(LocationNames.JourneyAssignKind, row.SeriesId, ct).ConfigureAwait(false)).Count > 0)
            {
                continue; // nobody waits, somebody is asked already, or the maker has come under it: then they make no request about themselves (R-1917)
            }

            var plan = new FieldJourneyPlan(row.SeriesId, company, row.Id, row.RowVersion, row.TargetKind, [], row.Rule?.RootElement, row.OrgUnitId, row.IncludeSubUnits, tomorrow, row.ValidTo, row.Note, version.Maker);
            await held.SubmitAsync(new HeldChangeRequest(LocationNames.JourneyAssignKind, Application.Generated.FieldJourneyAccess.Scope.Resource, row.SeriesId,
                System.Text.Json.JsonSerializer.Serialize(plan, System.Text.Json.JsonSerializerOptions.Web), row.Note), transaction, ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync($"update hrm.field_journeys set growth_asked_at = {now} where id = {row.Id}", ct).ConfigureAwait(false);
            asked++;
        }

        return asked;
    }
}
