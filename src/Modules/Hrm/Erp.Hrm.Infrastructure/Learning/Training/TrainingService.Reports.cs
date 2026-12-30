using System.Globalization;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Learning;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Learning;
using Erp.Hrm.Domain.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Learning.Training;

internal sealed partial class TrainingService
{
    private static string Exact(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>Training hours and cost by unit (slice S1.50b Build item 8): hours of learning completed in the period (the learning record) and the cost of the seats held in sessions that began in it (per currency, exact).</summary>
    public async Task<PeopleResult> HoursAndCostReportAsync(DateOnly? firstDay, DateOnly? lastDay, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LearningPermissions.ReadRecords, cancellationToken).ConfigureAwait(false)
            || !await permissions.HasPermissionAsync(LearningPermissions.ReadEnrolments, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var now = clock.UtcNow;
        var year = DateOnly.FromDateTime(now.UtcDateTime);
        var from = firstDay ?? new DateOnly(year.Year, 1, 1);
        var to = lastDay ?? new DateOnly(year.Year, 12, 31);
        if (to < from)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["lastDay"] = [TrainingRules.RangeInvalid] });
        }

        var records = await scope.ApplyAsync(db.Set<LearningRecord>().AsNoTracking(), LearningRecordAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var learned = await records.Where(r => r.CompletedOn >= from && r.CompletedOn <= to && !db.Set<LearningRecord>().Any(n => n.CorrectsRecordId == r.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);

        var enrolments = await scope.ApplyAsync(db.Set<SessionEnrollment>().AsNoTracking(), SessionEnrollmentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var held = await (from e in enrolments
                          join s in db.Set<CourseSession>().AsNoTracking() on e.SessionId equals s.Id
                          where e.CostAmount != null && (e.Status == "enrolled" || e.Status == "attended" || e.Status == "completed" || e.Status == "failed" || e.Status == "no_show") && s.Status != "cancelled"
                          select new { e.EmploymentId, e.CompanyId, e.CostAmount, e.CurrencyCode, s.StartAt }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var zones = new Dictionary<Guid, TimeZoneInfo>();
        var spent = new List<(Guid Employment, Guid Company, decimal Amount, string Currency)>();
        foreach (var h in held)
        {
            if (!zones.TryGetValue(h.CompanyId, out var zone))
            {
                zones[h.CompanyId] = zone = await applier.ZoneAsync(h.CompanyId, cancellationToken).ConfigureAwait(false);
            }

            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(h.StartAt, zone).DateTime);
            if (day >= from && day <= to)
            {
                spent.Add((h.EmploymentId, h.CompanyId, h.CostAmount!.Value, h.CurrencyCode ?? string.Empty));
            }
        }

        var people = learned.Select(r => (EmploymentId: r.EmploymentId, CompanyId: r.CompanyId)).Concat(spent.Select(s => (EmploymentId: s.Employment, CompanyId: s.Company))).Distinct().ToList();
        var units = await UnitsAsync(people, cancellationToken).ConfigureAwait(false);
        var unitNames = await UnitNamesAsync(units.Values, cancellationToken).ConfigureAwait(false);
        Guid? UnitOf(Guid employment) => units.GetValueOrDefault(employment);

        var rows = people.Select(p => UnitOf(p.EmploymentId)).Distinct().Select(unit => new
        {
            unitId = unit,
            unitName = unit is { } u ? unitNames.GetValueOrDefault(u) : null,
            people = people.Where(p => UnitOf(p.EmploymentId) == unit).Select(p => p.EmploymentId).Distinct().Count(),
            records = learned.Count(r => UnitOf(r.EmploymentId) == unit),
            hours = Exact(learned.Where(r => UnitOf(r.EmploymentId) == unit).Sum(r => r.Hours ?? 0m)),
            cost = spent.Where(s => UnitOf(s.Employment) == unit).GroupBy(s => s.Currency).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new { currency = g.Key, amount = Exact(g.Sum(x => x.Amount)) }).ToList(),
        }).OrderBy(r => r.unitName, StringComparer.Ordinal).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            from,
            to,
            rows,
            totals = new
            {
                records = learned.Count,
                hours = Exact(learned.Sum(r => r.Hours ?? 0m)),
                cost = spent.GroupBy(s => s.Currency).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new { currency = g.Key, amount = Exact(g.Sum(x => x.Amount)) }).ToList(),
            },
        });
    }

    /// <summary>
    /// Compliance of required training by unit (slice S1.50b Build item 5; G34, B165): each person counts once per rule, by the round in force today (<see cref="TrainingRules.StandOf"/>). Whoever completed the last
    /// round is trained, also while the next one has begun and is not due; those are counted beside it as well. Waived ones do not count in the share. Only people who work here today count (R-3883): what somebody who
    /// left did not finish stays in the list, never in the share.
    /// </summary>
    public async Task<PeopleResult> ComplianceReportAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LearningPermissions.ReadRequirements, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var rounds = await (await ScopedRequirementsAsync(cancellationToken).ConfigureAwait(false))
            .Where(r => db.Set<Employment>().Any(e => e.Id == r.EmploymentId && TrainingEngine.CurrentStatuses.Contains(e.Status))).ToListAsync(cancellationToken).ConfigureAwait(false);
        var all = rounds.GroupBy(r => (r.RuleId, r.EmploymentId)).Select(g => (g.Key.EmploymentId, g.First().CompanyId, Stand: TrainingRules.StandOf([.. TrainingRules.NewestFirst(g, r => r.RoundNo).Select(r => r.Status)]))).ToList();
        var units = await UnitsAsync([.. all.Select(r => (r.EmploymentId, r.CompanyId)).Distinct()], cancellationToken).ConfigureAwait(false);
        var unitNames = await UnitNamesAsync(units.Values, cancellationToken).ConfigureAwait(false);
        object Row(IEnumerable<(Guid EmploymentId, Guid CompanyId, string Stand)> group, Guid? unit, string? name)
        {
            var g = group.ToList();
            int Count(string stand) => g.Count(r => r.Stand == stand);
            var trained = Count(TrainingStatus.Completed) + Count(TrainingRules.RenewalAhead);
            return new
            {
                unitId = unit,
                unitName = name,
                employees = g.Select(r => r.EmploymentId).Distinct().Count(),
                completed = trained,
                renewalAhead = Count(TrainingRules.RenewalAhead),
                due = Count(TrainingStatus.Due),
                overdue = Count(TrainingStatus.Overdue),
                waived = Count(TrainingStatus.Waived),
                overdueEmployees = g.Where(r => r.Stand == TrainingStatus.Overdue).Select(r => r.EmploymentId).Distinct().Count(),
                compliancePct = TrainingRules.CompliancePct(trained, Count(TrainingStatus.Due) + Count(TrainingStatus.Overdue)),
            };
        }

        var rows = all.GroupBy(r => units.GetValueOrDefault(r.EmploymentId)).Select(g => (Unit: g.Key, Row: Row(g, g.Key, g.Key is { } u ? unitNames.GetValueOrDefault(u) : null)))
            .OrderBy(x => x.Unit is { } u ? unitNames.GetValueOrDefault(u) : null, StringComparer.Ordinal).Select(x => x.Row).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new { rows, totals = Row(all, null, null) });
    }

    /// <summary>Certifications that expire soon or have expired, by unit (slice S1.50b Build items 6 and 8); the rows are those of the certification list.</summary>
    public async Task<PeopleResult> ExpiringReportAsync(int? withinDays, Guid? unitId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LearningPermissions.ReadRecords, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var list = await CertificationListAsync(null, unitId, null, withinDays is { } w ? Math.Max(w, 0) : null, cancellationToken).ConfigureAwait(false);
        if (withinDays is null)
        {
            list = [.. list.Where(c => c.State != "valid")];
        }

        var employments = await db.Set<Employment>().AsNoTracking().Where(e => list.Select(c => c.Record.EmploymentId).Contains(e.Id)).Select(e => new { e.Id, e.CompanyId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var units = await UnitsAsync([.. employments.Select(e => (e.Id, e.CompanyId))], cancellationToken).ConfigureAwait(false);
        var unitNames = await UnitNamesAsync(units.Values, cancellationToken).ConfigureAwait(false);
        var byUnit = list.GroupBy(c => units.GetValueOrDefault(c.Record.EmploymentId)).Select(g => new
        {
            unitId = g.Key,
            unitName = g.Key is { } u ? unitNames.GetValueOrDefault(u) : null,
            expiring = g.Count(c => c.State == "expiring"),
            expired = g.Count(c => c.State == "expired"),
            valid = g.Count(c => c.State == "valid"),
        }).OrderBy(x => x.unitName, StringComparer.Ordinal).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new { rows = await CertificationRowsAsync([.. list.Take(MostRows)], cancellationToken).ConfigureAwait(false), byUnit });
    }
}
